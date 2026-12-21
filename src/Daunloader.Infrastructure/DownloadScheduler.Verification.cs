// Hold a challenged mirror and accept files the user downloads in the browser.
using System.Security.Cryptography;
using Daunloader.Core;
using Daunloader.PluginContracts;
using Microsoft.Data.Sqlite;

namespace Daunloader.Infrastructure;

public sealed partial class DownloadScheduler
{
    // Keep the 0.23.0 prefix so earlier failed rows can be opened without retrying.
    private const string VerificationError = "Resolving file link - " + TransferFailure.BrowserRequired;

    private static (string Package, string Host)? Mirror(DownloadJob job) =>
        job.SourcePlugin is { Length: > 0 } && WebUrl.IsPublicHttps(job.Source) && job.Source is { } page
            ? (job.PackageId, page.IdnHost) : null;

    public static bool NeedsVerification(DownloadJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.State == JobState.Failed && job.Error?.StartsWith(VerificationError, StringComparison.Ordinal) == true
            && Mirror(job) != null;
    }

    private void HoldRemainingParts((string Package, string Host) blocked)
    {
        var held = new List<DownloadJob>();
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (job.State != JobState.Queued || Mirror(job) != blocked) continue;
            retries.Remove(job.Id);
            jobs[i] = job with { State = JobState.Failed, Error = VerificationError };
            held.Add(jobs[i]);
        }
        if (held.Count > 0)
        {
            snapshot = null;
            state.SaveJobs(held);
        }
    }

    public int AvailableBrowserSlots
    {
        get
        {
            lock (gate)
            {
                return stopping || !policy.AllowsHour(clock.GetLocalNow().Hour) ? 0 : Math.Max(0, limit - running.Count);
            }
        }
    }

    // Invoke the user-approved save on the caller's thread. Native browser controls
    // require their owning dispatcher, but the queue can finish verification off-thread.
    public async Task<bool> RunBrowserDownloadAsync(string id,
        Func<string, IProgress<long>, CancellationToken, Task> saveAsync, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(saveAsync);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DownloadJob original;
        DownloadJob active;
        lock (gate)
        {
            var index = jobs.FindIndex(j => j.Id == id);
            if (stop.IsCancellationRequested || index < 0 || AvailableBrowserSlots == 0 ||
                running.ContainsKey(id) || !NeedsVerification(jobs[index])) return false;
            original = jobs[index];
            if (!Guid.TryParseExact(id, "N", out _) || !Path.IsPathFullyQualified(original.FilePath)) return false;

            // Browser bytes live in a separate temporary file. Keep the original resumable
            // checkpoint on disk until the new file has been verified and committed.
            active = original with { State = JobState.Active, Error = null, BytesReceived = 0, BytesPerSecond = 0 };
            jobs[index] = active;
            snapshot = null;
            running.Add(id, (stop, drained.Task));
        }

        var started = clock.GetTimestamp();
        var checking = false;
        void Report(long bytes)
        {
            lock (gate)
            {
                if (checking || stop.IsCancellationRequested || bytes <= active.BytesReceived ||
                    !running.TryGetValue(id, out var current) || current.Stop != stop) return;
                var elapsed = clock.GetElapsedTime(started).TotalSeconds;
                active = active with
                {
                    BytesReceived = bytes,
                    BytesPerSecond = elapsed < 0.25 ? 0 : (long)(bytes / elapsed)
                };
                jobs[jobs.FindIndex(j => j.Id == id)] = active;
                snapshot = null;
            }
        }

        var stage = "Preparing browser download";
        string? staging = null;
        var completed = false;
        try
        {
            var cancellation = stop.Token;
            cancellation.ThrowIfCancellationRequested();
            log?.Record(LogEvent.BrowserDownloadStarted, active);
            var folder = Path.GetDirectoryName(original.FilePath)!;
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $".{id}.{Guid.NewGuid():N}.browser");
            if (Path.Exists(original.FilePath) || Path.Exists(path)) throw new IOException("Destination exists");
            if (active.TotalBytes is long size && available(folder) is long free && size > free)
                throw new IOException("Insufficient space");
            staging = path;
            stage = "Saving browser download";
            cancellation.ThrowIfCancellationRequested();
            await saveAsync(path, new BrowserProgress(Report), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();

            stage = "Checking browser download";
            var file = new FileInfo(path);
            if (file.LinkTarget != null) throw new IOException("Linked partial file");
            if (!file.Exists || file.Length == 0) throw new InvalidDataException("Empty response");
            var length = file.Length;
            var stamp = file.LastWriteTimeUtc;
            if (original.TotalBytes is { } expected && length != expected)
                throw new InvalidDataException(length < expected ? "Response too short" : "Response too long");
            lock (gate)
            {
                checking = true;
                if (length < active.BytesReceived) throw new InvalidDataException("Response too short");
                active = active with { BytesReceived = length, TotalBytes = length, BytesPerSecond = 0 };
                jobs[jobs.FindIndex(j => j.Id == id)] = active;
                snapshot = null;
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false));
            if (original.Sha256 != null && !digest.Equals(original.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 mismatch");

            stage = "Saving verified browser file";
            CommitBrowserFile(active, file, stamp, digest, cancellation);
            completed = true;
            RemoveSupersededPart(original);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            lock (gate) log?.RecordBrowserStop(active, token.IsCancellationRequested, stopping, deferred.Contains(id));
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = TransferFailure.Describe(stage, ex);
            log?.RecordAttempt(active, failure with { Code = "Browser." + failure.Code }, 1, 0);
            return false;
        }
        finally
        {
            if (!completed && staging != null)
            {
                try { File.Delete(staging); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log?.Record(LogEvent.BrowserCleanupFailed, active);
                }
            }
            lock (gate)
            {
                running.Remove(id);
                deferred.Remove(id);
                if (!completed)
                {
                    jobs[jobs.FindIndex(j => j.Id == id)] = original;
                    snapshot = null;
                }
                drained.TrySetResult();
                Schedule();
            }
        }
    }

    private sealed class BrowserProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private void CommitBrowserFile(DownloadJob active, FileInfo file, DateTime stamp, string digest, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            file.Refresh();
            if (!jobs.Contains(active) || !file.Exists || file.LinkTarget != null || file.Length != active.BytesReceived ||
                file.LastWriteTimeUtc != stamp) throw new IOException("Browser file changed");
            File.Move(file.FullName, active.FilePath, overwrite: false);
            var finished = active with
            {
                State = JobState.Completed,
                Source = null,
                EntityTag = null,
                Sha256 = digest,
                Finished = clock.GetUtcNow()
            };
            try { Save(finished); }
            catch (SqliteException)
            {
                File.Move(active.FilePath, file.FullName, overwrite: false);
                throw;
            }
            log?.Record(LogEvent.Completed, finished);
        }
    }

    private static void RemoveSupersededPart(DownloadJob job)
    {
        if (job.BytesReceived <= 0) return;
        try
        {
            var part = new FileInfo(Path.Combine(Path.GetDirectoryName(job.FilePath)!, $".{job.Id}.part"));
            if (part.Exists && part.LinkTarget == null && part.Length == job.BytesReceived) part.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover partial doesn't change the completed file.
        }
    }
}
