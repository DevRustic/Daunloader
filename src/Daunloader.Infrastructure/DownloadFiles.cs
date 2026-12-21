// Chooses download folders, spots duplicates and checks saved files on disk.
using System.Security.Cryptography;
using Daunloader.Core;

namespace Daunloader.Infrastructure;

public static class DownloadFiles
{
    public static string Destination(string root, Uri first, int rule, string? fileName = null)
    {
        var name = fileName ?? DownloadScheduler.SuggestedName(first);
        var folder = rule switch
        {
            1 => Path.GetFileNameWithoutExtension(name) + " files",
            2 when ArchiveSets.Recognizes(name) => "Archives",
            2 => Path.GetExtension(name).ToUpperInvariant() switch
            {
                ".ZIP" or ".RAR" or ".7Z" or ".001" or ".TAR" or ".GZ" => "Archives",
                ".MP4" or ".MKV" or ".WEBM" or ".MP3" or ".FLAC" or ".WAV" => "Media",
                ".JPG" or ".JPEG" or ".GIF" or ".WEBP" or ".PNG" => "Images",
                ".TXT" or ".PDF" or ".MD" or ".DOCX" => "Documents",
                ".EXE" or ".MSI" or ".APPIMAGE" => "Applications",
                _ => "Other"
            },
            _ => null
        };
        if (folder == null)
        {
            return root;
        }

        return Path.Combine(root, folder);
    }

    public static bool HasDuplicates(IReadOnlyList<DownloadItem> items, IEnumerable<DownloadJob> existing, string directory)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(existing);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previous = existing.ToArray();
        foreach (var item in items)
        {
            var path = Path.Combine(directory, item.FileName ?? DownloadScheduler.SuggestedName(item.Source));
            if (!names.Add(path) || Path.Exists(path) || previous.Any(j =>
                string.Equals(path, j.FilePath, StringComparison.OrdinalIgnoreCase) ||
                j.Source == item.Source || item.Sha256 != null && string.Equals(j.Sha256, item.Sha256, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<DownloadJob> InspectAsync(DownloadJob job, bool verify, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(job);
        token.ThrowIfCancellationRequested();
        if (job.State != JobState.Completed)
        {
            return job;
        }

        var missingFolder = job.ExtractedTo != null && !Directory.Exists(job.ExtractedTo);
        var result = job with { OutputMissing = missingFolder };
        if (job.ArchiveRemoved)
        {
            // Never adopt an unrelated replacement at a deliberately retired archive path.
            return result;
        }

        try
        {
            var attributes = File.GetAttributes(job.FilePath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                return result with { Condition = FileCondition.Changed, CheckedWriteTicks = null };
            }

            var info = new FileInfo(job.FilePath);
            var stamp = info.LastWriteTimeUtc.Ticks;
            if (info.Length != job.BytesReceived)
            {
                return result with { Condition = FileCondition.Changed, CheckedWriteTicks = null };
            }

            var changed = job.CheckedWriteTicks is long previous ? stamp != previous :
                job.Finished is { } finished && stamp / TimeSpan.TicksPerMillisecond > finished.UtcTicks / TimeSpan.TicksPerMillisecond;
            if (!verify && job.CheckedWriteTicks == stamp && job.Condition is FileCondition.Original or FileCondition.Changed)
            {
                return result;
            }

            var condition = FileCondition.Original;
            if (job.Sha256 != null && (verify || changed || job.Condition != FileCondition.Original))
            {
                if (!await MatchesAsync(job, token).ConfigureAwait(false))
                {
                    condition = FileCondition.Changed;
                }
            }
            else if (job.Sha256 == null && (changed || job.Condition == FileCondition.Changed))
            {
                condition = FileCondition.Changed;
            }

            return result with { Condition = condition, CheckedWriteTicks = stamp };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return result with { Condition = FileCondition.Missing, CheckedWriteTicks = null };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return result with { Condition = FileCondition.Unreadable, CheckedWriteTicks = null };
        }
    }

    public static async Task<bool> MatchesAsync(DownloadJob file, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(file);
        var info = new FileInfo(file.FilePath);
        if (file.Sha256 == null || !info.Exists || info.LinkTarget != null || info.Length != file.BytesReceived)
        {
            return false;
        }

        await using var stream = new FileStream(file.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), file.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
