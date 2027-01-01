// Holds shared page state, preferences and plugin inventory for the main window.
using System.ComponentModel;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public enum Page { Dashboard, Downloads, Plugins, Settings }

public sealed class PluginRow(InstalledPlugin plugin, PluginRelease? release, string? status, bool configurable) : INotifyPropertyChanged
{
    public InstalledPlugin Plugin { get; private set; } = plugin;
    public PluginRelease? Release { get; private set; } = release;
    public string Name => Release?.DisplayName ?? PluginRelease.FriendlyName(Plugin.Id);
    public string? Status { get; private set; } = status;
    public bool Configurable { get; private set; } = configurable;
    public string? LocalPath { get; internal set; }
    public string? Problem { get; internal set; }
    public CatalogRow? Repair { get; internal set; }
    public bool CanRepair => Repair != null;
    public CatalogSync? Sync { get; internal set; }
    public bool HasSync => Sync != null;
    public bool IsFolder { get; internal set; }
    public string LocalKind => Release?.Source ?? "Local";
    public string LocalAction => Plugin.Enabled ? "Disable" : "Enable";
    public string SettingsAction => Status == "Not configured" ? "Set up" : "Configure";
    public string? StatusNote => Configurable && Status == "Not configured" ? null : Status;
    public string[] Users { get; internal set; } = [];
    public bool Unused => Users.Length == 0;
    public string Usage => Unused ? "Unused" : $"Used by {Users.Length}";
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Update(PluginRow row)
    {
        Plugin = row.Plugin;
        Release = row.Release;
        Status = row.Status;
        Configurable = row.Configurable;
        Problem = row.Problem;
        Repair = row.Repair;
        Sync = row.Sync;
        LocalPath = row.LocalPath;
        IsFolder = row.IsFolder;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}

public sealed record CatalogRow(PluginRelease Release, InstalledPlugin? Installed, bool Repair = false)
{
    public bool CanInstall => Installed is null || (!Installed.IsManual &&
        Version.TryParse(Installed.Version, out var existing) && (Version.Parse(Release.Version) > existing ||
            Repair && Version.Parse(Release.Version) == existing));
    public string ActionLabel => Repair ? "Repair" : Installed is null ? "Install" : "Update";
    public bool ShowCatalogAction => CanInstall && !Repair;
    public string Description => Release.Description ?? "No description provided.";
    public string Details => $"{Release.Publisher}   ·   v{Release.Version}   ·   API {Release.ApiVersion}";
}

public sealed partial class ShellViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IPreferencesStore settings;
    private readonly IStateStore state;
    private readonly CancellationTokenSource work = new();
    private Preferences preferences;
    private string? query;
    private JobState? filter;
    private bool issuesOnly;
    private readonly SignedChannel? channel;
    private readonly CatalogInstaller? installer;

    public ShellViewModel(IStateStore state, IPreferencesStore settings, SignedChannel? channel = null,
        UserPaths? paths = null, IAppUpdates? updates = null, bool enableTransfers = false, IGameProvider? provider = null,
        IReadOnlyList<IDownloadSource>? sources = null, IReadOnlyList<IGameProvider>? additionalProviders = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settings);
        this.state = state;
        profile = paths;
        this.settings = settings;
        Updates = updates;
        this.channel = channel;
        Log = paths == null ? null : new RecoveryLog(paths);
        if (paths != null || channel != null)
        {
            installer = new CatalogInstaller(channel, paths ?? throw new ArgumentNullException(nameof(paths)), state) { Log = Log };
            if (state is SqliteStateStore) localSettings = new ProviderSettings(paths) { Local = true };
        }

        preferences = settings.Read();
        injected = provider == null ? additionalProviders ?? [] : [provider, .. additionalProviders ?? []];
        injectedSources = sources ?? [];
        providerSettings = paths == null ? null : new ProviderSettings(paths);
        scheduler = enableTransfers ? new DownloadScheduler(state, preferences.MaxTransfers, resolve: ResolveFileAsync, log: Log) : null;
        Log?.Record(LogEvent.Started);
        scheduler?.Configure(preferences);
        scheduler?.ExpireHistory(preferences.RetentionIndex);
        Jobs = scheduler?.Current ?? state.Jobs();
        if (scheduler is { InterruptedCount: > 0 })
        {
            Log?.Record(LogEvent.Interrupted);
            var summary = scheduler.InterruptedCount == 1 ? "one interrupted download" : $"{scheduler.InterruptedCount} interrupted downloads";
            Report($"Recovered {summary}. Select Resume in Downloads to continue.");
        }

        PreviousUpdateFailed = Log?.CheckUpgrade(typeof(App).Assembly.GetName().Version!) == true;
        if (PreviousUpdateFailed)
        {
            Report("The previous update did not finish. Check for updates in Settings to try again.");
        }
        RefreshRows();
        Plugins = state.Plugins();
        ReloadProviders();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public CancellationToken WorkToken => work.Token;
    public Page Current { get; private set; }
    public bool Dashboard => Current == Page.Dashboard;
    public bool Downloads => Current == Page.Downloads;
    public bool PluginsPage => Current == Page.Plugins;
    public bool SearchVisible => Dashboard || Downloads;
    public bool Settings => Current == Page.Settings;
    public string? Feedback { get; private set; }
    public bool HasFeedback => !string.IsNullOrWhiteSpace(Feedback);
    public Preferences Preferences => preferences;
    public IReadOnlyList<DownloadJob> Jobs { get; private set; }
    public IReadOnlyList<InstalledPlugin> Plugins { get; private set; }
    public RecoveryLog? Log { get; }
    public bool HasLogs => Log != null;
    public IAppUpdates? Updates { get; }
    internal bool PreviousUpdateFailed { get; }
    public string? UpdateStatus { get; private set; }
    public string CheckLabel => UpdateStatus ?? "Check for updates";
    public int SettingsVisit { get; private set; }
    public bool IsChecking { get; private set; }
    public IReadOnlyList<CatalogRow> Catalog { get; private set; } = [];
    public string? CatalogStatus { get; private set; }
    public IEnumerable<CatalogRow> ProviderCatalog => Catalog.Where(row => DeveloperMode || row.Release.Access?.Service != true);
    public bool HasCatalog => ProviderCatalog.Any();
    public IReadOnlyList<CatalogRow> PluginUpdates { get; private set; } = [];
    public bool PluginUpdateAvailable => PluginUpdates.Count > 0;
    public string? PluginUpdateStatus { get; private set; }
    private IReadOnlyList<PluginRow>? rowsByPlugin;
    private IReadOnlyList<PluginRow> AllRows => rowsByPlugin ??= Plugins.Select(Row).ToArray();
    public IReadOnlyList<PluginRow> PluginRows => AllRows.Where(r => !r.Plugin.IsManual && r.Release?.Access?.Service != true).ToArray();
    public IReadOnlyList<PluginRow> Dependencies => AllRows.Where(r => !r.Plugin.IsManual && r.Release?.Access?.Service == true)
        .Select(r =>
        {
            r.Users = AllRows.Where(p => (!p.Plugin.IsManual || p.Plugin.Enabled) &&
                p.Release != null && PluginGraph.Needs(p.Release, r.Plugin.Id)).Select(p => p.Name).ToArray();
            return r;
        }).ToArray();
    public bool HasDependencies => Dependencies.Count != 0;
    public bool NoPlugins => PluginRows.Count == 0;
    public bool Empty => Jobs.Count == 0;
    public int Active => Jobs.Count(j => j.State == JobState.Active);
    public int Completed => Jobs.Count(j => j.State == JobState.Completed);
    public int Queued => Jobs.Count(j => j.State == JobState.Queued);
    public string ActiveLabel => Active == 1 ? "1 download active" : $"{Active} downloads active";
    public long BytesPerSecond => Jobs.Sum(j => j.BytesPerSecond);
    public string Speed => TransferRow.Size(BytesPerSecond) + "/s";
    public IEnumerable<DownloadJob> Recent => Jobs.Reverse().OrderByDescending(j => j.Date).Take(5);
    public bool NoMatches => !VisibleJobs.Any();
    public string EmptyMessage => issuesOnly ? "No file issues found" : historyRange != 0 || !string.IsNullOrWhiteSpace(historySearch) ? "No matching downloads" : filter is null ? "No downloads yet" : $"No {filter.ToString()!.ToLowerInvariant()} downloads";
    public string AppVersionLabel { get; } = $"Daunloader v{typeof(App).Assembly.GetName().Version?.ToString(3)}";

    public string? Query
    {
        get => query;
        set => SetQuery(value, suggest: true);
    }

    public bool HasQuery => !string.IsNullOrEmpty(query);

    private void SetQuery(string? value, bool suggest)
    {
        if (value == query) return;
        query = value;
        Cancel(ref request);
        DismissSuggestions();
        if (suggest)
        {
            if (HasQuery) _ = SuggestAsync();
            else ShowRecentSearches();
        }
        Feedback = null;
        Notify(nameof(Query), nameof(HasQuery), nameof(Feedback));
    }

    public int ThemeIndex
    {
        get => (int)preferences.Theme;
        set
        {
            if (Enum.IsDefined((BaseTheme)value) && value != ThemeIndex)
            {
                var next = (BaseTheme)value;
                Update(preferences with
                {
                    Theme = next,
                    ColorThemeAccent = ThemePalette.For(next) != null ? Accent.ThemeDefault : preferences.ColorThemeAccent
                });
            }
        }
    }

    internal Accent SelectedAccent => ThemePalette.For(preferences.Theme) == null
        ? preferences.Accent : preferences.ColorThemeAccent;

    public int AccentIndex
    {
        get => (int)SelectedAccent;
        set
        {
            if (Enum.IsDefined((Accent)value))
            {
                Update(ThemePalette.For(preferences.Theme) == null
                    ? preferences with { Accent = (Accent)value }
                    : preferences with { ColorThemeAccent = (Accent)value });
            }
        }
    }

    public bool CustomAccent => SelectedAccent == Accent.Custom;

    public string CustomColor
    {
        get => preferences.CustomColor;
        set
        {
            if (value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit))
            {
                Update(preferences with { CustomColor = value });
                Notify(nameof(CustomColor));
            }
        }
    }

    public bool ShowActivity
    {
        get => preferences.ShowActivity;
        set => Update(preferences with { ShowActivity = value });
    }

    public bool ShowUpdatePrompts
    {
        get => preferences.ShowUpdatePrompts;
        set => Update(preferences with { ShowUpdatePrompts = value });
    }

    public IReadOnlyList<string> AutoInstallOptions { get; } = ["Off", "App only", "App and installed plugins"];
    public bool CanSetAutoInstall => Updates?.InstallsInPlace == true && !IsChecking;
    public bool ManualPackageUpdates => Updates?.InstallsInPlace == false;
    public int AutoInstallIndex
    {
        get => (int)preferences.AutoInstall;
        set
        {
            if (Enum.IsDefined((StartupInstallMode)value)) Update(preferences with { AutoInstall = (StartupInstallMode)value });
        }
    }

    public void SetUpdateStatus(string? message, bool checking = false)
    {
        UpdateStatus = message;
        IsChecking = checking;
        Notify(nameof(UpdateStatus), nameof(IsChecking), nameof(CheckLabel), nameof(CanSetAutoInstall));
    }

    public void CatalogError(string message)
    {
        CatalogStatus = message;
        Notify(nameof(CatalogStatus));
    }

    public void RefreshCatalog()
    {
        Catalog = [];
        CatalogStatus = "No catalog connected.";
        if (channel != null)
        {
            try
            {
                CheckInstallations();
                Catalog = channel.Catalog(out var newer).Select(p =>
                {
                    var installed = Plugins.FirstOrDefault(local => local.Id == p.Id);
                    return new CatalogRow(p, installed, installed?.Version == p.Version && installations.GetValueOrDefault(p.Id).Problem != null);
                }).ToArray();
                CatalogStatus = newer switch
                {
                    0 => HasCatalog ? null : "No plugins are available.",
                    1 => "One plugin requires a newer version of Daunloader.",
                    _ => $"{newer} plugins require a newer version of Daunloader."
                };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                CatalogStatus = "The catalog is unavailable or could not be verified.";
            }
        }

        rowsByPlugin = null;
        PluginUpdates = Catalog.Where(row => row.Installed != null && !row.Repair && row.CanInstall).ToArray();
        PluginUpdateStatus = null;
        Notify(nameof(PluginRows), nameof(LocalRows), nameof(Dependencies), nameof(HasDependencies), nameof(ProviderCatalog), nameof(Catalog), nameof(CatalogStatus), nameof(HasCatalog),
            nameof(PluginUpdates), nameof(PluginUpdateAvailable), nameof(PluginUpdateStatus));
    }

    public void TogglePlugin(InstalledPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        var current = Plugins.FirstOrDefault(p => p.Id == plugin.Id);
        if (current is { IsManual: false })
        {
            var updated = current with { Enabled = !current.Enabled };
            state.Save(updated);
            Plugins = Plugins.Select(p => p.Id == updated.Id ? updated : p).ToArray();
            ReloadProviders(true);
            Notify(nameof(Plugins));
        }
    }

    private void RefreshInventory()
    {
        Plugins = state.Plugins();
        ReloadProviders();
        Notify(nameof(Plugins), nameof(NoPlugins));
        RefreshCatalog();
    }

    public void Navigate(Page page)
    {
        if (page == Page.Plugins)
        {
            RefreshCatalog();
        }

        if (Settings && page != Page.Settings)
        {
            SettingsVisit++;
            SetUpdateStatus(null, IsChecking);
        }

        Current = page;
        CloseDiscovery();
        Feedback = null;
        Notify(nameof(Current), nameof(Dashboard), nameof(Downloads), nameof(PluginsPage), nameof(Settings), nameof(SearchVisible), nameof(Feedback));
    }

    public void Filter(JobState? selection, bool issues = false)
    {
        issuesOnly = issues;
        filter = selection;
        RefreshRows();
        Notify(nameof(HistoryTotals), nameof(VisibleJobs), nameof(NoMatches), nameof(EmptyMessage));
    }

    public bool RequestExit(bool confirmed, Action? beforeClose = null)
    {
        RefreshJobs();
        if (Active + Queued > 0 && !confirmed)
        {
            return false;
        }

        if (scheduler != null)
        {
            scheduler.PauseAll();
            RefreshJobs();
        }
        else if (Active > 0)
        {
            state.PauseActiveJobs();
        }

        beforeClose?.Invoke();
        work.Cancel();
        return true;
    }

    public void Dispose()
    {
        scheduler?.Dispose();
        StopProviders();
        Log?.Record(LogEvent.Closed);
        work.Dispose();
    }

    private void Update(Preferences next)
    {
        if (next == preferences)
        {
            return;
        }

        var layoutChanged = next.DashboardOrder != preferences.DashboardOrder;
        var sourcesChanged = next.SourceOrder != preferences.SourceOrder;
        var metadataChanged = next.MetadataOrder != preferences.MetadataOrder;
        preferences = next;
        try
        {
            scheduler?.Configure(next);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            Report("Could not apply queue settings. Check free space.");
            return;
        }

        Notify(nameof(ShowSpeed), nameof(ShowEta), nameof(RetentionIndex));
        Notify(nameof(HttpsOnly), nameof(Tray), nameof(CloseToTray), nameof(MinimizeToTray), nameof(Notifications), nameof(MonitorClipboard), nameof(TaskProgress));
        Notify(nameof(AutoRefresh), nameof(FolderRule), nameof(AutoExtract), nameof(CleanArchives));
        Notify(nameof(ScheduleLabel), nameof(SpeedIndex), nameof(RetryCount), nameof(Scheduled), nameof(StartHour), nameof(EndHour));
        if (layoutChanged)
        {
            LoadDashboardOrder();
        }


        try
        {
            settings.Save(next);
            Feedback = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback = "Could not save preferences. Changes apply only to this session.";
        }

        if (sourcesChanged) LoadSourceOrder();
        if (metadataChanged) OrderMetadata();
        Notify(nameof(ShowRecent), nameof(NoSections), nameof(SearchOrderIndex), nameof(SourceLimitIndex));
        Notify(nameof(ShowPopular), nameof(ShowCalendar), nameof(PopularVisible), nameof(CalendarVisible));
        Notify(nameof(Preferences), nameof(ShowUpdatePrompts), nameof(AutoInstallIndex), nameof(ShowActivity), nameof(ThemeIndex), nameof(AccentIndex), nameof(CustomAccent), nameof(DownloadDirectory), nameof(TransferIndex), nameof(Feedback));
    }

    private void Notify(params string[] properties)
    {
        foreach (var property in properties)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
            if (property == nameof(Feedback))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasFeedback)));
            }
        }
    }
}
