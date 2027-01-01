// Defines the settings, download records and plugin state shared across the app.
namespace Daunloader.Core;

public enum BaseTheme { Dark, Light, Midnight, Graphite, Ivory, PastelPink, PowderBlue, Lavender, MintGreen, DeepBlue }
public enum Accent { Teal, SteelBlue, Rose, Amber, Coral, Mint, Violet, Sky, Custom, ThemeDefault }
public enum DashboardSection { Activity, Popular, Calendar, Recent }
public enum SearchOrder { Relevance, Title, Newest, Oldest }
public enum FileCondition { Original, Missing, Changed, Unreadable, ArchiveRemoved }
public enum JobState { Queued, Active, Paused, Completed, Failed }
public enum StartupInstallMode { Off, App, AppAndPlugins }

public sealed record Preferences(BaseTheme Theme = BaseTheme.Dark, Accent Accent = Accent.Teal,
    bool ShowActivity = true, bool ShowUpdatePrompts = true, string? DownloadDirectory = null,
    int MaxTransfers = 4, string CustomColor = "#AC93FA",
    bool ShowPopular = true, bool ShowCalendar = true, bool ShowRecent = true,
    IReadOnlyList<DashboardSection>? DashboardOrder = null, SearchOrder SearchOrder = SearchOrder.Relevance,
    string? TorrentClient = null, int SpeedIndex = 0, int RetryCount = 0,
    bool Scheduled = false, int StartHour = 22, int EndHour = 7,
    int FolderRule = 0, bool AutoExtract = false, bool CleanArchives = false,
    bool Tray = false, bool MinimizeToTray = false, bool Notifications = false, bool MonitorClipboard = false,
    bool TaskProgress = true, int RetentionIndex = 0, bool ShowSpeed = true, bool ShowEta = true,
    bool AutoRefresh = true, bool CloseToTray = false, Accent ColorThemeAccent = Accent.ThemeDefault,
    int SourceLimit = 5, IReadOnlyList<string>? SourceOrder = null, bool HttpsOnly = false,
    StartupInstallMode AutoInstall = StartupInstallMode.Off, IReadOnlyList<string>? MetadataOrder = null)
{
    public bool AllowsHour(int hour) => !Scheduled || StartHour == EndHour ||
        (StartHour < EndHour ? hour >= StartHour && hour < EndHour : hour >= StartHour || hour < EndHour);
    public int SpeedKiB => SpeedIndex switch
    {
        1 => 128,
        2 => 256,
        3 => 512,
        4 => 1024,
        5 => 2048,
        6 => 5120,
        7 => 10240,
        8 => 25600,
        _ => 0
    };

    public const int MaximumTransfers = 16;
    public const int MaximumSources = 20;
}

public sealed record DownloadJob(string Id, string PackageId, string FilePath, JobState State,
    long BytesReceived, long? TotalBytes, Uri? Source = null, string? EntityTag = null,
    string? Error = null, long BytesPerSecond = 0, string? PackageName = null, string? Sha256 = null,
    string? ExtractedTo = null, bool ArchiveKept = false, DateTimeOffset? Added = null, DateTimeOffset? Finished = null,
    FileCondition Condition = FileCondition.Original, long? CheckedWriteTicks = null, string? ExtractionError = null,
    bool OutputMissing = false, string? SourcePlugin = null)
{
    public DateTimeOffset? Date => Finished ?? Added;
    public bool ArchiveRemoved => Condition == FileCondition.ArchiveRemoved;
    public const string PasswordRequired = "Password required";
    public const string ExtractionCanceled = "Canceled · retry";
    public const string ExtractionInterrupted = "Interrupted · retry";
    public bool AwaitingExtraction => ExtractionError is PasswordRequired or ExtractionCanceled or ExtractionInterrupted;
    public bool Missing => Condition == FileCondition.Missing || ArchiveRemoved && OutputMissing;
    public bool Issue => Missing || Condition is FileCondition.Changed or FileCondition.Unreadable
        || OutputMissing || ExtractionError != null;
    public string Status => State != JobState.Completed ? State.ToString()
        : Missing ? "Missing"
        : Condition == FileCondition.Changed ? "Changed"
        : Condition == FileCondition.Unreadable ? "Unavailable"
        : ExtractionError == PasswordRequired ? "Locked"
        : AwaitingExtraction ? "Not extracted"
        : ExtractionError != null ? "Extraction failed"
        : OutputMissing ? "Folder missing"
        : ExtractedTo != null ? "Extracted" : "Completed";

    public string? StatusDetail => State != JobState.Completed ? Error
        : Missing ? ArchiveRemoved ? "The extracted folder is missing." : "The original file is missing."
        : Condition == FileCondition.Changed ? "The file no longer matches the saved download."
        : Condition == FileCondition.Unreadable ? "Could not read the file. Check access and retry."
        : ExtractionError ?? (OutputMissing ? "The extracted folder is missing." :
            ExtractedTo != null ? $"Extracted to {ExtractedTo}" : null);

    public double Progress => Missing ? 0 : State == JobState.Completed ? 100 :
        TotalBytes is > 0 ? 100d * BytesReceived / TotalBytes.Value : 0;
    public string Name => Path.GetFileName(FilePath);
    public bool Pending => State is JobState.Active or JobState.Queued;
}

public sealed record DownloadItem(Uri Source, string? Sha256 = null, string? FileName = null);

public sealed record InstalledPlugin(string Id, string Version, bool Enabled, bool IsManual);

public interface IPreferencesStore
{
    Preferences Read();
    void Save(Preferences preferences);
}

public interface IStateStore
{
    IReadOnlyList<string> RecentSearches(int offset = 0, int count = int.MaxValue);
    void RememberSearch(string title, string? linkedTitle = null);
    string? RecallTitle(string query);
    void ForgetSearch(string? title);
    IReadOnlyList<DownloadJob> Jobs();
    IReadOnlyList<InstalledPlugin> Plugins();
    void Save(DownloadJob job);
    void SaveJobs(IReadOnlyList<DownloadJob> jobs, IReadOnlyCollection<string>? removeIds = null);
    void SaveOrder(IReadOnlyList<string> ids);
    void Save(InstalledPlugin plugin);
    void RemovePlugin(string id);
    void DisableManualPlugins();
    void PauseActiveJobs();
}
