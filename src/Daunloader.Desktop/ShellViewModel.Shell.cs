// Manages tray preferences, clipboard recognition and one notification per listing.
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    public bool Tray
    {
        get => preferences.Tray;
        set => Update(preferences with
        {
            Tray = value,
            CloseToTray = value && preferences.CloseToTray,
            MinimizeToTray = value && preferences.MinimizeToTray
        });
    }

    public bool MinimizeToTray
    {
        get => preferences.MinimizeToTray;
        set => Update(preferences with { MinimizeToTray = value, Tray = value || Tray });
    }

    public bool CloseToTray
    {
        get => preferences.CloseToTray;
        set => Update(preferences with { CloseToTray = value, Tray = value || Tray });
    }

    public bool Notifications
    {
        get => preferences.Notifications;
        set => Update(preferences with { Notifications = value });
    }

    public static IEnumerable<string> DownloadNotifications(IReadOnlyList<DownloadJob> previous, IReadOnlyList<DownloadJob> current)
    {
        var before = previous.ToDictionary(j => j.Id, j => j.State);
        foreach (var package in current.GroupBy(j => j.PackageId))
        {
            if (package.Any(j => j.State is not (JobState.Completed or JobState.Failed)) ||
                !package.Any(j => !before.TryGetValue(j.Id, out var old) || old != j.State)) continue;

            var first = package.First();
            var count = package.Count();
            var failed = package.Count(j => j.State == JobState.Failed);
            var title = first.PackageName;
            if (string.IsNullOrWhiteSpace(title)) title = count == 1 ? first.Name : "Download";
            title = new string(title.Where(c => !char.IsControl(c)).Take(160).ToArray());
            if (package.Any(DownloadScheduler.NeedsVerification))
            {
                if (!previous.Any(j => j.PackageId == first.PackageId && DownloadScheduler.NeedsVerification(j)))
                    yield return $"{title} · Continue on the file host";
                continue;
            }
            var summary = (count, failed) switch
            {
                (1, 0) => "Completed",
                (1, _) => "Failed",
                (_, 0) => $"{count} files completed",
                _ => $"{failed} of {count} files failed"
            };
            yield return $"{title} · {summary}";
        }
    }

    public bool HttpsOnly
    {
        get => preferences.HttpsOnly;
        set => Update(preferences with { HttpsOnly = value });
    }

    public bool MonitorClipboard
    {
        get => preferences.MonitorClipboard;
        set => Update(preferences with { MonitorClipboard = value });
    }

    public bool TaskProgress
    {
        get => preferences.TaskProgress;
        set => Update(preferences with { TaskProgress = value });
    }

    public static bool IsClipboardLink(string? text) => text is { Length: > 0 and <= 4096 }
        && !text.Any(char.IsWhiteSpace) && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (DownloadScheduler.IsDirectLink(uri) || uri.Scheme == "magnet" && TorrentTarget.Parse(text) != null);

    public bool RecognizeLink(string? text)
    {
        if (!MonitorClipboard || !SearchVisible || !string.IsNullOrWhiteSpace(Query) || !IsClipboardLink(text))
        {
            return false;
        }

        Query = text;
        return true;
    }

    public int TaskPercent
    {
        get
        {
            var active = Jobs.Where(j => j.State == JobState.Active).ToArray();
            if (!TaskProgress || active.Length == 0)
            {
                return -2;
            }

            return active.All(j => j.TotalBytes is > 0)
                ? (int)(100 * active.Sum(j => (double)j.BytesReceived) / active.Sum(j => (double)j.TotalBytes!.Value)) : -1;
        }
    }
}
