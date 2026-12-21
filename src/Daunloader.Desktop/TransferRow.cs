// Formats progress, speed, status and errors for a single download or package.
using System.ComponentModel;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed class TransferRow(DownloadJob job, DownloadJob[]? children = null, bool expanded = false, bool child = false, bool canPrioritize = true) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public DownloadJob Job { get; private set; } = job;
    public IReadOnlyList<DownloadJob> Files { get; private set; } = children ?? [job];
    public bool Group => Files.Count > 1;
    public string Name => Group ? $"{Job.PackageName} ({Files.Count})" : Job.Name;
    public bool CanMove => canPrioritize && !Child && Files.Any(f => f.State is JobState.Paused or JobState.Queued);
    public string MoveLabel => $"Move {Name}";
    public string Details => Job.Date is { } date ? $"{Job.FilePath}\n{(Job.Finished.HasValue ? "Completed" : "Added")} {date.LocalDateTime:g}" : Job.FilePath;
    public bool Child => child;
    public string Arrow => expanded ? "⌄" : "›";
    private DownloadJob Summary => !Group || Job.State != JobState.Completed ? Job :
        Files.FirstOrDefault(f => f.Issue) ?? (Files.All(f => f.ExtractedTo != null) ? Files[0] : Job);
    private bool Waiting => Job.State == JobState.Failed && Files.Any(DownloadScheduler.NeedsVerification);
    public string Status => Waiting ? "Open site" : Summary.Status;
    public string? StatusDetail
    {
        get
        {
            if (Waiting) return "Choose Open site to continue downloading from the host.";
            if (Group && Job.State == JobState.Failed && Files.FirstOrDefault(f => f.State == JobState.Failed) is { } failed)
                return $"{Files.Count(f => f.State == JobState.Failed)} of {Files.Count} failed · {failed.Name}\n{failed.Error}";
            return Group && Summary.Issue ? $"{Summary.Name} - {Summary.StatusDetail}" : Summary.StatusDetail;
        }
    }
    public bool Failed => (Job.State == JobState.Failed || Summary.Issue) && !Warning;
    private bool Warning => Waiting || Summary.Condition is FileCondition.Changed or FileCondition.Unreadable
        || Summary.AwaitingExtraction && !Summary.Missing;
    public bool Active => Job.State == JobState.Active;
    public bool Paused => Job.State == JobState.Paused || Warning;
    public bool Completed => Job.State == JobState.Completed && !Summary.Issue;
    public string? Subtitle
    {
        get
        {
            if (Group && Files.Any(f => f.Issue))
            {
                return $"{Files.Count(f => f.Issue)} of {Files.Count} affected";
            }

            if (Job.Missing || Job.Condition is FileCondition.Changed or FileCondition.Unreadable)
            {
                return null;
            }

            if (Job.ExtractionError != null)
            {
                return Job.ExtractionError;
            }

            if (Files.All(f => f.ArchiveRemoved))
            {
                return "Archive removed";
            }

            if (Group && Files.Any(f => f.ArchiveRemoved))
            {
                return $"{Files.Count(f => f.ArchiveRemoved)} removed";
            }

            return Files.All(f => f.ExtractedTo != null) && Files.Any(f => !f.ArchiveKept) ? "Archive present" : null;
        }
    }

    public bool HasSubtitle => Subtitle != null;
    public double Progress => Group && Files.Any(f => f.Missing) && Job.TotalBytes is > 0
        ? 100d * Files.Where(f => !f.Missing).Sum(f => f.BytesReceived) / Job.TotalBytes.Value : Job.Progress;
    public string Percent => Job.TotalBytes.HasValue ? $"{Progress:0}%" : "-";
    public string Amount => Job.Missing ? "0 B" :
        Job.TotalBytes.HasValue && Job.State != JobState.Completed
        ? $"{Size(Job.BytesReceived)} / {Size(Job.TotalBytes.Value)}" : Size(Files.Where(f => !f.Missing).Sum(f => f.BytesReceived));
    public string Rate => Job.BytesPerSecond > 0 ? Size(Job.BytesPerSecond) + "/s" : "-";
    public string Remaining => Job.TotalBytes is long total && Job.BytesPerSecond > 0
        ? Duration((total - Job.BytesReceived) / Job.BytesPerSecond) : "-";

    public void Refresh(TransferRow value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (Job != value.Job || !Files.SequenceEqual(value.Files))
        {
            Job = value.Job;
            Files = value.Files;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    private static string Duration(long seconds) => seconds switch
    {
        < 60 => $"{seconds}s",
        < 3600 => $"{seconds / 60}m {seconds % 60}s",
        _ => $"{seconds / 3600}h {seconds % 3600 / 60}m"
    };

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:0.#} KB",
        < 1073741824 => $"{bytes / 1048576d:0.#} MB",
        _ => $"{bytes / 1073741824d:0.##} GB"
    };
}
