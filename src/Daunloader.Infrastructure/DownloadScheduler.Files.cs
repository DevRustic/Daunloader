// Updates the queue after file checks, removals and archive extraction.
using Daunloader.Core;

namespace Daunloader.Infrastructure;

public sealed partial class DownloadScheduler
{
    public async Task RefreshFilesAsync(IReadOnlyList<DownloadJob> files, bool verify, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(files);
        List<(DownloadJob Before, DownloadJob After)> changes = [];
        foreach (var job in files)
        {
            var updated = await DownloadFiles.InspectAsync(job, verify, token).ConfigureAwait(false);
            if (updated != job)
            {
                changes.Add((job, updated));
            }
        }

        if (changes.Count > 0)
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                // A slow scan must not resurrect removed rows or undo a more recent extraction.
                var positions = jobs.Index().ToDictionary(pair => pair.Item.Id, pair => pair.Index);
                var valid = changes.Where(c => positions.TryGetValue(c.Before.Id, out var i) && jobs[i] == c.Before)
                    .Select(c => c.After).ToArray();
                state.SaveJobs(valid);
                foreach (var item in valid)
                {
                    jobs[positions[item.Id]] = item;
                }

                snapshot = null;
            }
        }
    }

    public async Task RemoveAsync(IReadOnlySet<string> ids, bool deleteFiles, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(ids);
        token.ThrowIfCancellationRequested();
        Task[] draining;
        lock (gate)
        {
            SetPaused(ids, true);
            draining = running.Where(pair => ids.Contains(pair.Key)).Select(pair => pair.Value.Worker).ToArray();
        }

        // Leave the UI thread even when these jobs have no workers left to drain.
        await Task.WhenAll(draining).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var selected = Current.Where(j => ids.Contains(j.Id)).ToArray();
        if (selected.Length == 0) return;
        // Bound disk contention and commit progress between groups of large archives.
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token };
        var batches = deleteFiles ? selected.Chunk(64) : [selected];
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            var files = batch.Select(job => RemovalTarget(job, deleteFiles)).ToArray();
            if (deleteFiles)
            {
                await Parallel.ForEachAsync(batch.Index(), options, async (entry, ct) =>
                {
                    var (index, job) = entry;
                    if (files[index] != null && job.State == JobState.Completed && job.Sha256 != null &&
                        !await DownloadFiles.MatchesAsync(job, ct).ConfigureAwait(false))
                        throw new IOException("The file has changed.");
                }).ConfigureAwait(false);
            }

            CommitRemoval(batch, files, deleteFiles, token);
        }
    }

    private void CommitRemoval(DownloadJob[] batch, FileInfo?[] files, bool deleteFiles, CancellationToken token)
    {
        lock (gate)
        {
            var positions = jobs.Index().ToDictionary(p => p.Item.Id, p => p.Index);
            if (batch.Any(j => !positions.TryGetValue(j.Id, out var i) || jobs[i] != j))
                throw new InvalidOperationException("The selection changed.");

            var removed = new HashSet<string>();
            var retained = new List<DownloadJob>();
            try
            {
                foreach (var (index, job) in batch.Index())
                {
                    token.ThrowIfCancellationRequested();
                    if (files[index] is { } file) DeleteUnchanged(file, job.BytesReceived);
                    if (deleteFiles && job.ExtractedTo != null)
                        retained.Add(job with { Condition = FileCondition.ArchiveRemoved, ArchiveKept = false, CheckedWriteTicks = null });
                    else
                        removed.Add(job.Id);
                }
            }
            finally
            {
                // A later locked file or cancellation must not undo earlier successful removals.
                state.SaveJobs(retained, removed);
                foreach (var job in retained) jobs[positions[job.Id]] = job;
                jobs.RemoveAll(j => removed.Contains(j.Id));
                snapshot = null;
            }
        }
    }

    private static FileInfo? RemovalTarget(DownloadJob job, bool deleteFiles)
    {
        if (job.Pending) throw new InvalidOperationException("The selection changed.");
        if (deleteFiles && job.Condition != FileCondition.Original)
            throw new InvalidOperationException("Cannot delete a missing or changed file.");

        var path = job.FilePath;
        if (job.State != JobState.Completed)
        {
            if (!Guid.TryParseExact(job.Id, "N", out _) || !deleteFiles && job.BytesReceived > 0)
                throw new InvalidOperationException("A partial file still exists.");
            path = Path.Combine(Path.GetDirectoryName(path)!, $".{job.Id}.part");
        }

        if (!deleteFiles) return null;
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        if (file.LinkTarget != null || file.Length != job.BytesReceived)
            throw new IOException("The file has changed.");
        return file;
    }

    private static void DeleteUnchanged(FileInfo file, long length)
    {
        var stamp = file.LastWriteTimeUtc;
        file.Refresh();
        if (!file.Exists || file.LinkTarget != null || file.Length != length || file.LastWriteTimeUtc != stamp)
            throw new IOException("The file has changed.");
        file.Delete();
    }

    public void KeepArchives(IReadOnlyList<DownloadJob> archives)
    {
        ArgumentNullException.ThrowIfNull(archives);
        lock (gate)
        {
            foreach (var file in archives.Where(jobs.Contains))
            {
                Save(file with { ArchiveKept = true });
            }
        }
    }

    public void BeginExtraction(IReadOnlyList<DownloadJob> archives)
    {
        ArgumentNullException.ThrowIfNull(archives);
        lock (gate)
        {
            var ids = archives.Select(a => a.Id).ToHashSet();
            var current = jobs.Where(j => ids.Contains(j.Id) && j.State == JobState.Completed &&
                j.Condition == FileCondition.Original).ToArray();
            if (current.Length != archives.Count)
            {
                throw new InvalidOperationException("The selection changed.");
            }

            // Only a restart sees this checkpoint. A normal exit from extraction replaces it.
            state.SaveJobs(current.Select(j => j with { ExtractionError = DownloadJob.ExtractionInterrupted }).ToArray());
        }
    }

    public void RecordExtraction(IReadOnlyList<DownloadJob> archives, string directory) =>
        SaveArchiveResult(archives, file => file with
        {
            ExtractedTo = directory,
            ArchiveKept = false,
            ExtractionError = null,
            OutputMissing = false
        });

    public void RecordExtractionError(IReadOnlyList<DownloadJob> archives, string error) =>
        SaveArchiveResult(archives, file => file with { ExtractionError = error });

    private void SaveArchiveResult(IReadOnlyList<DownloadJob> archives, Func<DownloadJob, DownloadJob> update)
    {
        ArgumentNullException.ThrowIfNull(archives);
        lock (gate)
        {
            var ids = archives.Select(j => j.Id).ToHashSet();
            var updated = jobs.Where(j => ids.Contains(j.Id) && j.State == JobState.Completed && !j.ArchiveRemoved)
                .Select(update).ToArray();
            state.SaveJobs(updated);
            foreach (var file in updated)
            {
                jobs[jobs.FindIndex(j => j.Id == file.Id)] = file;
            }

            snapshot = null;
        }
    }
}
