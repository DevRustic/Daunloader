// Records download events and checks whether a staged app update finished.
using System.Globalization;
using Daunloader.Core;
using Daunloader.Hosting;
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

public enum LogEvent
{
    Started, Closed, Interrupted, Completed, Failed, UpdateStaged, UpdateFailed, Updated, UnhandledError,
    Added, Missing, Changed, Unavailable, Restored, Extracted, ExtractionFailed, ArchiveRemoved, Retrying,
    BrowserDownloadStarted, BrowserDownloadCanceled, BrowserCleanupFailed,
    BrowserPageOpened, BrowserHostMismatch, BrowserNameMismatch, SourceResponse, BrowserNavigation, FileResponse
}

public sealed class RecoveryLog(UserPaths paths, TimeProvider? clock = null)
{
    private readonly Lock gate = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private DateTimeOffset nextCleanup;
    private string LogFile => Path.Combine(paths.Logs, "events.log");
    private string Marker => Path.Combine(paths.Root, "update.pending");
    public string DirectoryPath => paths.Logs;

    // Only the final name is useful here. Exclude URLs, folders, query strings and line breaks.
    private static string Label(DownloadJob? job)
    {
        if (job == null)
        {
            return "";
        }

        var name = job.Name.Split('?', '#')[0];
        var clean = new string(name.Where(c => !char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
            .Take(180).ToArray());
        return Guid.TryParseExact(job.Id, "N", out _) ? $" [{job.Id[..8]}] {clean}" : $" {clean}";
    }

    public void Record(LogEvent kind, DownloadJob? job = null) => Write(kind, job, "");

    // The caller supplies a short reason from ArchiveExtractor or ArchiveSets, never a library exception.
    internal void RecordExtractionIssue(DownloadJob job, string reason) =>
        Write(LogEvent.ExtractionFailed, job, $" | {reason}");

    internal void RecordAttempt(DownloadJob job, TransferFailure failure, int attempt, int retrySeconds)
    {
        var retry = retrySeconds > 0 ? $" retry_in={retrySeconds}s" : "";
        var package = Guid.TryParseExact(job.PackageId, "N", out _) ? $" package={job.PackageId[..8]}" : "";
        var plugin = ValidId(job.SourcePlugin) ? $" plugin={job.SourcePlugin}" : "";
        var total = job.TotalBytes?.ToString(CultureInfo.InvariantCulture) ?? "?";
        var details = $" | {failure.Detail} | {failure.Code}{plugin}{package} attempt={attempt} bytes={job.BytesReceived}/{total}{retry}";
        Write(retrySeconds > 0 ? LogEvent.Retrying : LogEvent.Failed, job, details);
    }

    // Only signed download-source operations have a public host label. Discard the rest of the URI.
    internal void RecordSourceResponse(string pluginId, PluginAccess? access, string operation,
        WebRequest request, WebResponse? response, long elapsedMs)
    {
        if (access?.Downloads != true || operation is not ("sources" or "find" or "files" or "fileList" or "resolve" or "workflow") ||
            request.Method is not ("GET" or "POST") || !Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) ||
            !NetworkBroker.Allowed(access, uri) || !ValidId(pluginId)) return;
        var result = response == null ? "result=no-response"
            : $"http={response.Status} type={ContentKind(response.ContentType)} response_bytes={response.Data.Length}";
        Write(LogEvent.SourceResponse, null,
            $" | plugin={pluginId} stage={operation} host={uri.IdnHost} method={request.Method} {result} elapsed_ms={elapsedMs}");
    }

    internal void RecordFileResponse(DownloadJob job, int status, string? contentType, long? length)
    {
        if (job.SourcePlugin == null) return;
        var size = length?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        Write(LogEvent.FileResponse, job, $" | http={status} type={ContentKind(contentType)} content_length={size}");
    }

    internal void RecordNavigation(DownloadJob job, int status, int browserError) =>
        Write(LogEvent.BrowserNavigation, job, $" | http={(status > 0 ? status.ToString(CultureInfo.InvariantCulture) : "none")} browser_error={browserError}");

    internal void RecordBrowserStop(DownloadJob job, bool closed, bool stopping, bool scheduled)
    {
        var cause = closed ? "caller" : stopping ? "pause-all" : scheduled ? "schedule" : "queue";
        Write(LogEvent.BrowserDownloadCanceled, job, $" | cause={cause} bytes={job.BytesReceived}");
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 100 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    // Media type parameters and arbitrary server-supplied text can carry private data.
    private static string ContentKind(string? value) => value?.Split(';', 2)[0].Trim().ToLowerInvariant() switch
    {
        "text/html" or "application/xhtml+xml" => "html",
        "application/json" => "json",
        "text/plain" => "text",
        "application/octet-stream" => "binary",
        "application/zip" or "application/vnd.rar" or "application/x-rar-compressed" or "application/x-7z-compressed" => "archive",
        null or "" => "unknown",
        _ => "other"
    };

    public void Clear()
    {
        lock (gate)
        {
            File.Delete(LogFile);
            File.Delete(LogFile + ".1");
        }
    }

    // Both size-limited files can contain a mix of old and recent events.
    private static void Expire(string file, DateTimeOffset cutoff)
    {
        if (!File.Exists(file)) return;
        var rows = File.ReadAllLines(file);
        var kept = rows.Where(row => row.IndexOf(' ') is > 0 and var end &&
            DateTimeOffset.TryParseExact(row.AsSpan(0, end), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) && date >= cutoff).ToArray();
        if (kept.Length == 0) File.Delete(file);
        else if (kept.Length != rows.Length) File.WriteAllLines(file, kept);
    }

    private void Write(LogEvent kind, DownloadJob? job, string details)
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(paths.Logs);
                var log = LogFile;
                var now = time.GetUtcNow();
                if (now >= nextCleanup)
                {
                    Expire(log, now.AddDays(-7));
                    Expire(log + ".1", now.AddDays(-7));
                    nextCleanup = now.AddHours(1);
                }
                if (new FileInfo(log) is { Exists: true, Length: >= 262144 })
                {
                    File.Move(log, log + ".1", true);
                }

                File.AppendAllText(log, string.Create(CultureInfo.InvariantCulture, $"{now:O} {kind}{Label(job)}{details}\n"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging is best-effort even on full disks.
            }
        }
    }

    public void Stage(Version requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        Directory.CreateDirectory(paths.Root);
        File.WriteAllText(Marker, requested.ToString(3));
        Record(LogEvent.UpdateStaged);
    }

    public bool CheckUpgrade(Version installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        try
        {
            if (!File.Exists(Marker))
            {
                return false;
            }

            var complete = Version.TryParse(File.ReadAllText(Marker), out var requested) && installed >= requested;
            File.Delete(Marker);
            Record(complete ? LogEvent.Updated : LogEvent.UpdateFailed);
            return !complete;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
