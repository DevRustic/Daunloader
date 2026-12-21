// Turns queue changes into grouped download rows and speed samples.
using Daunloader.Core;
using Daunloader.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    private readonly HashSet<string> expanded = [];
    private readonly DownloadScheduler? scheduler;
    public IReadOnlyList<TransferRow> Rows { get; private set; } = [];
    private long? lastSample;
    public IReadOnlyList<long> SpeedHistory { get; private set; } = new long[61];
    public string PeakLabel => SpeedHistory.Max() is > 0 and var peak ? $"Peak {TransferRow.Size(peak)}/s" : "Idle";
    public int Paused => Jobs.Count(job => job.State == JobState.Paused);
    public int Failed => Jobs.Count(job => job.State == JobState.Failed);

    public void SampleSpeed(long second, long speed)
    {
        if (lastSample >= second)
        {
            return;
        }

        var elapsed = (int)Math.Min(61, second - (lastSample ?? (second - 1)));
        lastSample = second;
        if (speed == 0 && SpeedHistory.All(value => value == 0))
        {
            return;
        }

        // Leave gaps at zero after sleep or a delayed UI tick. Never extrapolate throughput.
        var samples = new long[61];
        for (var i = elapsed; i < samples.Length; i++)
        {
            samples[i - elapsed] = SpeedHistory[i];
        }

        samples[^1] = speed;
        SpeedHistory = samples;
        Notify(nameof(SpeedHistory), nameof(PeakLabel));
    }

    public string Received => TransferRow.Size(Jobs.Sum(j => j.BytesReceived));
    public string DownloadDirectory => preferences.DownloadDirectory ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Daunloader");
    public IReadOnlyList<int> TransferChoices { get; } = Enumerable.Range(1, Preferences.MaximumTransfers).ToArray();
    public int TransferIndex
    {
        get => Math.Clamp(preferences.MaxTransfers, 1, Preferences.MaximumTransfers) - 1;
        set
        {
            if (value is >= 0 and < Preferences.MaximumTransfers)
            {
                Update(preferences with { MaxTransfers = value + 1 });
            }
        }
    }

    public bool CustomClient => preferences.TorrentClient != null;
    public string ClientLabel => preferences.TorrentClient ?? "System default";
    public void SelectClient(string? path)
    {
        Update(preferences with { TorrentClient = path });
        Notify(nameof(CustomClient), nameof(ClientLabel));
    }

    public void SelectFolder(string path) => Update(preferences with { DownloadDirectory = path });

    public Uri? ImportLink() => scheduler != null && Uri.TryCreate(Query?.Trim(), UriKind.Absolute, out var source)
        && DownloadScheduler.IsDirectLink(source) ? source : null;

    public bool AddDownload(Uri source, string? pluginId = null) => ChangeQueue(() => scheduler!.Add(source, Destination(source, pluginId)));

    public bool AddPackage(IReadOnlyList<DownloadItem> items, string name, string? pluginId = null) =>
        ChangeQueue(() => scheduler!.AddPackage(items, Destination(items[0].Source, pluginId, items[0].FileName), name, pluginId));

    public void Expand(string package)
    {
        if (!expanded.Add(package))
        {
            expanded.Remove(package);
        }

        RefreshRows();
    }

    public void Pause(IReadOnlySet<string> ids, bool paused) =>
        ChangeQueue(() => scheduler!.SetPaused(ids, paused));

    public async Task RemoveAsync(IReadOnlySet<string> ids, bool deleteFiles)
    {
        await scheduler!.RemoveAsync(ids, deleteFiles, WorkToken);
        RefreshJobs();
    }

    public void Report(string? message)
    {
        Feedback = message;
        Notify(nameof(Feedback));
    }

    private bool ChangeQueue(Action change)
    {
        try
        {
            change();
            RefreshJobs();
            Feedback = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or ArgumentException)
        {
            Feedback = ex is ArgumentException { Message: "HTTPS required" } ? "Use an HTTPS link or turn off Require HTTPS in Settings."
                : "Could not save this download. Check the destination and free disk space.";
            return false;
        }
        finally
        {
            Notify(nameof(Feedback));
        }
    }

    public void RefreshJobs()
    {
        if (scheduler == null)
        {
            return;
        }

        var snapshot = scheduler.Current;
        if (!ReferenceEquals(Jobs, snapshot))
        {
            RecordChanges(snapshot);
            QueueArchives(snapshot);
            Jobs = snapshot;
            RefreshRows();
            Notify(nameof(Jobs), nameof(Empty), nameof(Active), nameof(Queued), nameof(Completed), nameof(ActiveLabel),
                nameof(Paused), nameof(Failed), nameof(Speed), nameof(Received), nameof(Recent), nameof(HistoryTotals), nameof(VisibleJobs), nameof(NoMatches));
        }
    }

    private void RecordChanges(IReadOnlyList<DownloadJob> snapshot)
    {
        if (Log == null)
        {
            return;
        }

        var previous = Jobs.ToDictionary(j => j.Id);
        foreach (var job in snapshot)
        {
            var old = previous.GetValueOrDefault(job.Id);
            if (old != null && (job.Condition != old.Condition || job.OutputMissing != old.OutputMissing))
            {
                Log.Record(job.Missing || job.OutputMissing ? LogEvent.Missing : job.Condition switch
                {
                    FileCondition.Changed => LogEvent.Changed,
                    FileCondition.Unreadable => LogEvent.Unavailable,
                    FileCondition.ArchiveRemoved => LogEvent.ArchiveRemoved,
                    _ => LogEvent.Restored
                }, job);
            }

            if (job.ExtractionError != null && job.ExtractionError != old?.ExtractionError)
            {
                Log.RecordExtractionIssue(job, job.ExtractionError);
            }
            else if (job.ExtractedTo != null && job.ExtractedTo != old?.ExtractedTo)
            {
                Log.Record(LogEvent.Extracted, job);
            }
        }
    }

    internal static DownloadJob[] VerificationFiles(IEnumerable<DownloadJob> selection)
    {
        var pending = selection.Where(DownloadScheduler.NeedsVerification).ToArray();
        if (pending.Length == 0) return [];
        var first = pending[0];
        return pending.Where(j => j.PackageId == first.PackageId && j.SourcePlugin == first.SourcePlugin &&
            j.Source!.IdnHost == first.Source!.IdnHost).ToArray();
    }

    public string? VerificationNotice
    {
        get
        {
            var files = VerificationFiles(VisibleJobs);
            if (files.Length == 0) return null;
            var name = files[0].PackageName ?? files[0].Name;
            return $"{files[0].Source!.IdnHost} · {name}" + (files.Length > 1 ? $" ({files.Length} files)" : "");
        }
    }

    internal bool CanOpenSite(DownloadJob job) =>
        DownloadScheduler.NeedsVerification(job) &&
        scheduler!.Current.Any(j => j.Id == job.Id && j.Source == job.Source && DownloadScheduler.NeedsVerification(j)) &&
        providers.TryGetValue(job.SourcePlugin!, out var provider) &&
        Daunloader.Hosting.NetworkBroker.Allowed(provider.Release.Access, job.Source!);

    internal int AvailableBrowserSlots => scheduler!.AvailableBrowserSlots;

    internal async Task<bool> RunBrowserDownloadAsync(DownloadJob file, BrowserFile offer, CancellationToken token)
    {
        if (!CanOpenSite(file)) return false;
        var task = scheduler!.RunBrowserDownloadAsync(file.Id, offer.SaveAsync, token);
        RefreshJobs();
        var saved = await task;
        if (!token.IsCancellationRequested) RefreshJobs();
        return saved;
    }

    private void RefreshRows()
    {
        Notify(nameof(VerificationNotice));
        var current = BuildRows().ToArray();
        if (!Rows.Select(r => r.CanMove).SequenceEqual(current.Select(r => r.CanMove)) || !Rows.Select(r => r.Job.Id).SequenceEqual(current.Select(j => j.Job.Id)))
        {
            Rows = current;
            Notify(nameof(Rows));
            return;
        }

        for (var i = 0; i < current.Length; i++)
        {
            Rows[i].Refresh(current[i]);
        }
    }

    private IEnumerable<TransferRow> BuildRows()
    {
        foreach (var group in VisibleJobs.GroupBy(j => j.PackageId))
        {
            var files = group.OrderBy(j => j.Added).ToArray();
            if (files.Length == 1)
            {
                yield return new TransferRow(files[0], canPrioritize: historyOrder == 0);
                continue;
            }

            var open = expanded.Contains(group.Key);
            var state = files.Any(f => f.State == JobState.Failed && !DownloadScheduler.NeedsVerification(f)) ? JobState.Failed
                : files.Any(f => f.State == JobState.Active) ? JobState.Active
                : files.Any(DownloadScheduler.NeedsVerification) ? JobState.Failed
                : files.Any(f => f.State == JobState.Queued) ? JobState.Queued
                : files.Any(f => f.State == JobState.Paused) ? JobState.Paused : JobState.Completed;
            var header = files[0] with
            {
                Id = "group-" + group.Key,
                PackageName = files[0].PackageName ?? "Package",
                BytesReceived = files.Sum(f => f.BytesReceived),
                TotalBytes = files.All(f => f.TotalBytes.HasValue) ? files.Sum(f => f.TotalBytes) : null,
                BytesPerSecond = files.Sum(f => f.BytesPerSecond),
                Condition = FileCondition.Original,
                ExtractedTo = null,
                ExtractionError = null,
                OutputMissing = false,
                State = state,
                Error = files.FirstOrDefault(f => f.State == JobState.Failed)?.Error
            };
            yield return new TransferRow(header, files, open, canPrioritize: historyOrder == 0);
            if (open)
            {
                foreach (var item in files)
                {
                    yield return new TransferRow(item, child: true);
                }
            }
        }
    }
}
