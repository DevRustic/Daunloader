// Loads enabled plugins, applies their settings and plans updates with dependencies.
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    private readonly Dictionary<string, ProviderHandle> providers = [];
    private volatile IPackageSource[] fileSources = [];

    private Task<Uri> ResolveFileAsync(string pluginId, Uri page, CancellationToken token) =>
        fileSources.FirstOrDefault(s => s.Id == pluginId)?.ResolveAsync(page, token)
        ?? throw new InvalidDataException("Plugin unavailable");

    internal IDownloadSource? SourceFor(SourceButton button) =>
        SourceButtons.Contains(button) ? sources.FirstOrDefault(s => s.Id == button.Source.PluginId) : null;
    private readonly Dictionary<string, string> destinations = [];
    private readonly Dictionary<string, string> statuses = [];
    private readonly Dictionary<string, (PluginRelease? Release, string? Problem)> installations = [];
    private void CheckInstallations()
    {
        installations.Clear();
        if (installer == null) return;
        foreach (var plugin in Plugins.Where(p => !p.IsManual))
            installations[plugin.Id] = installer.CheckInstallation(plugin);
    }
    private readonly ProviderSettings? providerSettings;
    private readonly IReadOnlyList<IGameProvider> injected;
    private readonly List<IGameProvider> metadata = [];
    private IGameProvider? games => metadata.FirstOrDefault(p => p is not IndexedGames);
    private CancellationTokenSource? providerLifetime;
    public string CatalogSource => channel?.Source ?? "";
    public bool HasProvider => games != null;
    private string ProviderName(IProviderPlugin provider) =>
        providers.GetValueOrDefault(provider.Id)?.Release.DisplayName ?? PluginRelease.FriendlyName(provider.Id);

    public string CatalogCaption => ShowingGame ? "" : string.Join(" · ", metadata.Select(ProviderName));

    private PluginRow Row(InstalledPlugin plugin)
    {
        providers.TryGetValue(plugin.Id, out var handle);
        if (plugin.IsManual)
        {
            LocalPluginReview? copy = null;
            try { copy = installer?.ApprovedLocal(plugin); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                statuses[plugin.Id] = "Copy unavailable";
            }
            return new(plugin, copy?.Release, statuses.GetValueOrDefault(plugin.Id), handle?.Provider.Settings.Count > 0)
            {
                LocalPath = copy?.Path,
                Sync = syncs.GetValueOrDefault(plugin.Id),
                IsFolder = copy?.IsFolder == true
            };
        }
        var (release, problem) = installations.GetValueOrDefault(plugin.Id);
        var offer = Catalog.FirstOrDefault(c => c.Release.Id == plugin.Id);
        if (release?.Help == null) release = offer?.Release ?? release;
        if (problem != null && offer?.CanInstall != true) problem += " No compatible package is available in this catalog.";
        return new(plugin, release, statuses.GetValueOrDefault(plugin.Id), problem == null && handle?.Provider.Settings.Count > 0)
        {
            Problem = problem ?? startupErrors.GetValueOrDefault(plugin.Id),
            Sync = syncs.GetValueOrDefault(plugin.Id),
            Repair = problem != null && offer?.CanInstall == true ? offer : null
        };
    }

    private void StopProviders()
    {
        ClearSources();
        fileSources = [];
        providerLifetime?.Cancel();
        providerLifetime?.Dispose();
        providerLifetime = null;
        DismissSuggestions();
        Cancel(ref request);
        Cancel(ref calendarRequest);
        caches.Clear();
        syncs.Clear();
        foreach (var handle in providers.Values) handle.Dispose();
        providers.Clear();
        sources.Clear();
        statuses.Clear();
        startupErrors.Clear();
        destinations.Clear();
        metadata.Clear();
    }

    private readonly Dictionary<string, string> startupErrors = [];

    internal void ReloadProviders(bool preserveRows = false)
    {
        StopProviders();
        CheckInstallations();
        providerLifetime = CancellationTokenSource.CreateLinkedTokenSource(WorkToken);
        metadata.AddRange(injected);
        sources.AddRange(injectedSources);
        foreach (var plugin in Plugins.Where(p => p.Enabled && (!p.IsManual || DeveloperMode)).OrderBy(p => p.IsManual))
        {
            try
            {
                var (release, problem) = installations.GetValueOrDefault(plugin.Id);
                if (problem != null) continue;
                if (release is { Access: null })
                {
                    statuses[plugin.Id] = "Update required";
                    continue;
                }
                var missing = release?.Access?.Requires.FirstOrDefault(need => !need.Optional &&
                    (!Plugins.Any(p => p.Id == need.Id && !p.IsManual && p.Enabled && need.Accepts(p.Version)) ||
                        installations.GetValueOrDefault(need.Id).Problem != null));
                if (missing != null)
                {
                    startupErrors[plugin.Id] = $"Requires {PluginRelease.FriendlyName(missing.Id)} {missing.Minimum} or a compatible version. Check shared dependencies.";
                    continue;
                }
                var handle = installer?.OpenProvider(plugin);
                if (handle == null) continue;
                providers[plugin.Id] = handle;
                var provider = handle.Provider;
                var values = StoreFor(plugin).Load(provider);
                if (provider.Validate(values) != null)
                {
                    statuses[plugin.Id] = "Not configured";
                    continue;
                }
                provider.Configure(values);
                var folder = provider.Settings.SingleOrDefault(f => f.Kind == SettingKind.Directory);
                if (folder != null && !string.IsNullOrWhiteSpace(values[folder.Key]) && folder.Accepts(values[folder.Key]))
                    destinations[plugin.Id] = values[folder.Key];
                if (provider is IGameProvider gameProvider) metadata.Add(gameProvider);
                if (provider is IGameIndexProvider catalog && profile != null)
                    metadata.Add(new IndexedGames(catalog, profile, plugin.IsManual));
                if (provider is IDownloadSource source) sources.Add(source);
                if (provider.Settings.Any(f => f.Kind == SettingKind.Secret) && !StoreFor(plugin).CanPersist(plugin.Id))
                    statuses[plugin.Id] = "Session only";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                startupErrors[plugin.Id] = ex switch
                {
                    InvalidDataException => "PluginHost rejected the package or one of its dependencies.",
                    UnauthorizedAccessException => "Access denied while opening the plugin or its settings.",
                    TimeoutException => "The plugin took too long to start.",
                    IOException => "Could not read plugin files or connect to PluginHost.",
                    _ => "The plugin failed during startup. Check its settings and try enabling it again."
                };
            }
        }
        fileSources = sources.OfType<IPackageSource>().ToArray();
        CloseDiscovery();
        LoadDashboardOrder();
        LoadSourceOrder();
        OrderMetadata();
        foreach (var index in metadata.OfType<IndexedGames>()) _ = SyncIndexAsync(index, providerLifetime.Token);
        if (preserveRows && rowsByPlugin != null)
        {
            foreach (var row in rowsByPlugin) row.Update(Row(Plugins.Single(p => p.Id == row.Plugin.Id)));
        }
        else
        {
            rowsByPlugin = null;
            Notify(nameof(PluginRows), nameof(LocalRows));
        }
        Notify(nameof(HasProvider), nameof(PopularVisible), nameof(CalendarVisible), nameof(NoSections));
    }

    internal ProviderHandle? OpenSettings(InstalledPlugin plugin) => installer?.OpenProvider(plugin);
    internal ProviderSettings Store => providerSettings ?? throw new InvalidOperationException();
    internal ProviderSettings StoreFor(InstalledPlugin plugin) => plugin.IsManual ? localSettings! : Store;

    public async Task<bool> RefreshPluginsAsync()
    {
        if (channel != null)
        {
            try { await channel.RefreshAsync(WorkToken); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CatalogError("Could not refresh the signed catalog. Try again later.");
                return false;
            }
        }
        RefreshCatalog();
        return channel == null || HasCatalog;
    }

    internal CatalogRow[] PlanPlugins(IReadOnlyList<CatalogRow> requested)
    {
        if (installer == null || IsChecking) return [];
        try
        {
            return installer.Plan(requested.Select(r => r.Release).ToArray(), requested.Any(r => r.Repair))
                .Select(p => Catalog.Single(row => row.Release == p)).ToArray();
        }
        catch (InvalidDataException ex) { ShowPluginStatus(ex.Message); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or SqliteException or UnauthorizedAccessException)
        {
            ShowPluginStatus("Refresh the catalog and try again.");
        }
        return [];
    }

    internal CatalogRow[] PlanAutomaticUpdates()
    {
        if (installer == null) return [];
        try
        {
            var installed = installer.VerifiedInventory(Plugins);
            var available = Catalog.Select(row => row.Release).ToArray();
            return PluginGraph.PlanAutomatic(installed, available)
                .Select(release => Catalog.Single(row => row.Release == release)).ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // An unreadable receipt leaves the update for manual review.
            return [];
        }
    }

    internal void RemovePlugin(PluginRow row)
    {
        if (installer == null || IsChecking) return;
        try
        {
            installer.Remove(row.Plugin, Store);
            RefreshInventory();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowPluginStatus($"Could not remove {row.Name}. Check its dependencies and try again.");
        }
    }

    internal async Task InstallAsync(IReadOnlyList<CatalogRow> reviewed, bool approved, Func<bool>? canContinue = null)
    {
        if (!approved || IsChecking || reviewed.Count == 0 || installer == null || channel == null) return;
        var updating = reviewed.All(row => row.Installed != null || row.Release.Access?.Service == true);
        var failures = new List<string>();
        var installed = 0;
        var newServices = 0;
        var token = WorkToken;
        SetUpdateStatus(updating ? "Updating plugins…" : "Installing plugin…", checking: true);
        try
        {
            for (var i = 0; i < reviewed.Count; i++)
            {
                var row = reviewed[i];
                var release = row.Release;
                if (canContinue?.Invoke() == false) break;
                if (updating)
                    ShowPluginStatus($"Updating {release.DisplayName} ({i + 1} of {reviewed.Count})…");
                try
                {
                    if (!row.CanInstall || !Catalog.Contains(row)) throw new InvalidOperationException();
                    await channel.FetchAsync(release, approved, token);
                    if (canContinue?.Invoke() == false) break;
                    await Task.Run(() => installer.Install(release, approved, row.Repair), token);
                    installed++;
                    if (row.Installed == null && release.Access?.Service == true) newServices++;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                    or InvalidOperationException or SqliteException or HttpRequestException or OperationCanceledException)
                {
                    failures.Add(release.DisplayName);
                    if (token.IsCancellationRequested) return;
                }
            }

            if (installed > 0) RefreshInventory();
            if (!updating && failures.Count == 0 && reviewed.Count > 1)
                ShowPluginStatus("Plugin and required dependencies installed.");
            if (!updating && failures.Count > 0)
                CatalogError("Could not install the plugin. Refresh the catalog and try again.");
            if (updating)
            {
                var updated = installed - newServices;
                var summary = updated == 1 && reviewed.Any(row => row.Repair) ? "Plugin installation repaired." : updated switch
                {
                    0 => "",
                    1 => "Updated 1 plugin.",
                    _ => $"Updated {updated} plugins."
                };
                if (newServices > 0)
                    summary += newServices == 1 ? " Installed 1 shared dependency." : $" Installed {newServices} shared dependencies.";
                if (failures.Count > 0) summary += $" Could not update {string.Join(", ", failures)}. Refresh and try again.";
                ShowPluginStatus(summary.TrimStart());
            }
        }
        catch (SqliteException)
        {
            ShowPluginStatus("Could not reload installed plugins. Restart Daunloader to check their versions.");
        }
        finally
        {
            SetUpdateStatus(null);
        }
    }

    private void ShowPluginStatus(string message)
    {
        PluginUpdateStatus = message;
        Notify(nameof(PluginUpdateStatus));
    }
}
