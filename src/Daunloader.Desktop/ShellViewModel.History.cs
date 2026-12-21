// Filters and sorts download history and totals the visible files.
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    private readonly UserPaths? profile;
    public bool HasEmbeddedBrowser => profile != null && OperatingSystem.IsWindows();
    public bool CanClearHistory => scheduler != null;

    internal async Task ClearHistoryAsync()
    {
        if (scheduler == null) return;
        var queued = awaitingExtraction.SelectMany(ids => ids).ToHashSet();
        var selection = Jobs.Where(j => j.State == JobState.Completed && !queued.Contains(j.Id))
            .Select(j => j.Id).ToHashSet();
        var count = await Task.Run(() => scheduler.ClearCompletedHistory(selection));
        RefreshJobs();
        Report(count == 0 ? "No completed downloads to clear." : "Completed history cleared.");
    }

    internal async Task ClearBrowserDataAsync()
    {
        if (profile == null) return;
        if (Jobs.Any(j => j.Pending))
        {
            Report("Pause downloads before clearing browser data.");
            return;
        }
        Report(await App.ClearBrowserAsync(profile));
    }

    private string? historySearch;
    private int historyOrder;
    private int historyRange;
    public IReadOnlyList<string> SortOptions { get; } = ["Queue order", "Newest first", "Oldest first", "Name A-Z", "Largest first"];
    public IReadOnlyList<string> RangeOptions { get; } = ["All dates", "Today", "Last 7 days", "Last 30 days", "Undated"];
    public IReadOnlyList<string> RetentionOptions { get; } = ["Forever", "7 days", "30 days", "90 days", "365 days"];

    public int RetentionIndex
    {
        get => preferences.RetentionIndex;
        set => Update(preferences with { RetentionIndex = value });
    }

    public string? HistorySearch
    {
        get => historySearch;
        set
        {
            historySearch = value;
            Filter(filter, issuesOnly);
            Notify(nameof(HistorySearch));
        }
    }

    public int HistoryOrder
    {
        get => historyOrder;
        set
        {
            historyOrder = value;
            Filter(filter, issuesOnly);
            Notify(nameof(HistoryOrder));
        }
    }

    public int HistoryRange
    {
        get => historyRange;
        set
        {
            historyRange = value;
            Filter(filter, issuesOnly);
            Notify(nameof(HistoryRange));
        }
    }

    public void ResetHistory()
    {
        historySearch = null;
        historyRange = historyOrder = 0;
        Filter(null);
        Notify(nameof(HistoryRange), nameof(HistorySearch), nameof(HistoryOrder));
    }

    public string HistoryTotals
    {
        get
        {
            var files = VisibleJobs.ToArray();
            var complete = files.Where(j => j.State == JobState.Completed && !j.Issue).ToArray();
            var problems = files.Count(j => j.Issue);
            var failed = files.Count(j => j.State == JobState.Failed && !DownloadScheduler.NeedsVerification(j));
            var details = failed > 0 ? $"   ·   {failed} failed" : "";
            details += problems switch { 0 => "", 1 => "   ·   1 file issue", _ => $"   ·   {problems} file issues" };
            return $"{files.Length} shown   ·   {complete.Length} completed ({TransferRow.Size(complete.Sum(j => j.BytesReceived))}){details}";
        }
    }

    public IEnumerable<DownloadJob> VisibleJobs
    {
        get
        {
            var search = historySearch?.Trim();
            var start = DateTime.Today.AddDays(historyRange switch { 2 => -6, 3 => -29, _ => 0 });
            var matching = Jobs.Where(j => (issuesOnly ? j.Issue : filter == null || filter == j.State && (filter != JobState.Completed || !j.Issue))
                && (string.IsNullOrEmpty(search) || j.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || j.PackageName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)
                && (historyRange switch
                {
                    0 => true,
                    4 => j.Date == null,
                    _ => j.Date?.LocalDateTime >= start
                }));

            return historyOrder switch
            {
                1 => matching.OrderByDescending(j => j.Date),
                2 => matching.OrderBy(j => j.Date ?? DateTimeOffset.MaxValue),
                3 => matching.OrderBy(j => j.Name, StringComparer.OrdinalIgnoreCase),
                4 => matching.OrderByDescending(j => j.TotalBytes ?? j.BytesReceived),
                _ => matching
            };
        }
    }
}
