// Chooses download destinations, checks saved files and schedules archive extraction.
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    public IReadOnlyList<string> FolderRules { get; } = ["Use chosen folder", "Folder per download", "Group by file type"];
    public int FolderRule
    {
        get => preferences.FolderRule;
        set => Update(preferences with { FolderRule = value });
    }

    public bool AutoExtract
    {
        get => preferences.AutoExtract;
        set => Update(preferences with { AutoExtract = value });
    }

    public bool CleanArchives
    {
        get => preferences.CleanArchives;
        set => Update(preferences with { CleanArchives = value });
    }

    public string Destination(Uri first, string? pluginId = null, string? fileName = null) =>
        DownloadFiles.Destination(pluginId == null ? DownloadDirectory : destinations.GetValueOrDefault(pluginId, DownloadDirectory),
            first, FolderRule, fileName);

    // Only schedule extraction on a transition observed in this session. Never scan old history for cleanup.
    private readonly Queue<string[]> awaitingExtraction = new();

    private void QueueArchives(IReadOnlyList<DownloadJob> next)
    {
        if (!AutoExtract)
        {
            return;
        }

        var completed = Jobs.Where(j => j.State == JobState.Completed).Select(j => j.Id).ToHashSet();
        var added = next.Where(j => j.State == JobState.Completed && !completed.Contains(j.Id))
            .Select(j => j.PackageId).ToHashSet();
        if (added.Count == 0)
        {
            return;
        }

        foreach (var set in ArchiveSets.Plan(next.Where(j => added.Contains(j.PackageId))))
        {
            if (set.Files.All(f => f.State == JobState.Completed && f.ExtractedTo == null)
                && set.Files.Any(f => !completed.Contains(f.Id)))
            {
                awaitingExtraction.Enqueue(set.Files.Select(f => f.Id).ToArray());
            }
        }
    }

    public DownloadJob[]? NextArchive()
    {
        while (awaitingExtraction.TryDequeue(out var ids))
        {
            var files = Jobs.Where(j => ids.Contains(j.Id) && j.ExtractedTo == null).ToArray();
            if (AutoExtract && files.Length == ids.Length)
            {
                return files;
            }
        }

        return null;
    }

    public ArchiveSet[] SelectedArchives(IReadOnlyList<DownloadJob> selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var ids = selection.Select(f => f.Id).ToHashSet();
        var packages = selection.Select(f => f.PackageId).ToHashSet();
        return ArchiveSets.Plan(Jobs.Where(j => packages.Contains(j.PackageId)))
            .Where(s => s.Files.Any(f => ids.Contains(f.Id))).ToArray();
    }

    public void MarkArchiveIssue(ArchiveSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.Problem != null && set.Files.All(f => f.State == JobState.Completed))
        {
            scheduler?.RecordExtractionError(set.Files, set.Problem);
            RefreshJobs();
        }
    }

    public bool AutoRefresh
    {
        get => preferences.AutoRefresh;
        set => Update(preferences with { AutoRefresh = value });
    }

    public async Task CheckFilesAsync(IReadOnlyList<DownloadJob> files, bool verify)
    {
        if (scheduler == null)
        {
            return;
        }

        var token = WorkToken;
        await Task.Run(() => scheduler.RefreshFilesAsync(files, verify, token), token);
        if (!token.IsCancellationRequested)
        {
            RefreshJobs();
        }
    }

    public async Task ExtractAsync(IReadOnlyList<DownloadJob> files, string directory,
        IProgress<ArchiveProgress>? progress = null, Func<bool, Task<string?>>? requestPassword = null,
        bool large = false, bool? cleanup = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        var remove = (cleanup ?? CleanArchives) && files.All(f => f.Sha256 != null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, WorkToken);
        var token = stop.Token;
        string? password = null;
        var kind = ArchiveSets.Plan(files).FirstOrDefault()?.Kind ?? ArchiveKind.Zip;
        scheduler!.BeginExtraction(files);
        while (true)
        {
            string target;
            try
            {
                target = await Task.Run(() => ArchiveExtractor.Extract(files, directory, token, password, progress, large), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                scheduler.RecordExtractionError(files, DownloadJob.ExtractionCanceled);
                RefreshJobs();
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or OverflowException)
            {
                var reason = ArchiveExtractor.Reason(ex, kind);
                if (requestPassword != null && reason is ArchiveExtractor.Locked or ArchiveExtractor.Rejected)
                {
                    password = await requestPassword(reason == ArchiveExtractor.Rejected);
                    if (!string.IsNullOrEmpty(password))
                    {
                        continue;
                    }

                    reason = ArchiveExtractor.Locked;
                }

                scheduler.RecordExtractionError(files, reason);
                RefreshJobs();
                if (!token.IsCancellationRequested && ex is (FileNotFoundException or DirectoryNotFoundException
                    or InvalidDataException { Message: "Archive has changed." }))
                {
                    await CheckFilesAsync(Jobs.Where(j => files.Any(f => f.Id == j.Id)).ToArray(), true);
                }

                return;
            }

            scheduler.RecordExtraction(files, target);
            RefreshJobs();
            if (remove && (cleanup ?? CleanArchives) && !token.IsCancellationRequested)
            {
                progress?.Report(new ArchiveProgress("Cleaning up", 0, 0, 0));
                await RemoveAsync(files.Select(f => f.Id).ToHashSet(), true);
            }

            return;
        }
    }

    public void KeepArchives(DownloadJob[] files) => ChangeQueue(() => scheduler?.KeepArchives(files));
}
