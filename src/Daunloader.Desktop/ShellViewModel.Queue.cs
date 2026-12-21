// Applies speed limits, retry settings, download hours and queue order.
namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    public IReadOnlyList<string> SpeedOptions { get; } = ["Unlimited", "128 KB/s", "256 KB/s", "512 KB/s", "1 MB/s", "2 MB/s", "5 MB/s", "10 MB/s", "25 MB/s"];
    public IReadOnlyList<string> Hours { get; } = Enumerable.Range(0, 24).Select(h => $"{h:00}:00").ToArray();
    public IReadOnlyList<string> RetryOptions { get; } = ["Off", "Once", "Twice", "3 attempts", "4 attempts", "5 attempts"];

    public int SpeedIndex
    {
        get => preferences.SpeedIndex;
        set => Update(preferences with { SpeedIndex = value });
    }

    public int RetryCount
    {
        get => preferences.RetryCount;
        set => Update(preferences with { RetryCount = value });
    }

    public bool Scheduled
    {
        get => preferences.Scheduled;
        set => Update(preferences with { Scheduled = value });
    }

    public int StartHour
    {
        get => preferences.StartHour;
        set => Update(preferences with { StartHour = value });
    }

    public int EndHour
    {
        get => preferences.EndHour;
        set => Update(preferences with { EndHour = value });
    }

    public void MoveDownload(string package, string target) => ChangeQueue(() => scheduler?.MovePackage(package, target));

    public string ScheduleLabel => StartHour == EndHour ? "Daily download hours   ·   All day" :
        $"Daily download hours   {StartHour:00}:00 - {EndHour:00}:00   ·   Local time";

    public void TickQueue()
    {
        try
        {
            scheduler?.Tick();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            Report("Could not start a queued download. Check free space.");
        }
    }
}
