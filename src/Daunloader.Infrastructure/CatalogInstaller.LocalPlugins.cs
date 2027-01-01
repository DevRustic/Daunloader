// Local copies never count as signed receipts and never participate in catalog updates.
using Daunloader.Core;

namespace Daunloader.Infrastructure;

public sealed partial class CatalogInstaller
{
    private readonly PluginPolicy localPolicy = new(state, []);
    private SqliteStateStore LocalStore => state as SqliteStateStore ?? throw new InvalidOperationException();

    internal bool DeveloperMode => localPolicy.DeveloperMode;

    internal void SetDeveloperMode(bool enabled, bool consent) => localPolicy.SetDeveloperMode(enabled, consent);

    internal LocalPluginReview ReviewLocal(string path, bool isFolder, string? expectedId = null)
    {
        if (!DeveloperMode) throw new UnauthorizedAccessException();
        var review = LocalPluginReview.Read(path, isFolder);
        if (expectedId != null && expectedId != review.Release.Id)
            throw new InvalidDataException("The plugin ID changed. Import it separately.");
        CheckLocal(review.Release);
        return review;
    }

    internal void InstallLocal(LocalPluginReview review, string? confirmedFingerprint)
    {
        localPolicy.RequirePermission(review.Package.Fingerprint, confirmedFingerprint);
        CheckLocal(review.Release);
        LocalStore.SaveLocal(review);
    }

    internal LocalPluginReview? ApprovedLocal(InstalledPlugin plugin)
    {
        if (!plugin.IsManual || !DeveloperMode) return null;
        return LocalStore.ReadLocal(plugin);
    }

    private PluginRelease? DependencyRelease(InstalledPlugin plugin) =>
        plugin.IsManual ? ApprovedLocal(plugin)?.Release : CheckInstallation(plugin).Release;

    private void CheckLocalConsumers(PluginRelease[] plan, IReadOnlyList<InstalledPlugin> rows)
    {
        if (!DeveloperMode || !plan.Any(item => item.Access?.Service == true)) return;
        foreach (var plugin in rows.Where(p => p.IsManual && p.Enabled))
        {
            var local = ApprovedLocal(plugin);
            if (local == null) continue;
            foreach (var need in local.Release.Access!.Requires)
            {
                if (!need.Optional && plan.Any(p => p.Id == need.Id && !need.Accepts(p.Version)))
                    throw new InvalidDataException($"Disable {local.Release.DisplayName} before updating its service.");
            }
        }
    }

    private void CheckLocal(PluginRelease candidate)
    {
        var rows = state.Plugins();
        IReadOnlyList<PluginRelease> verified = [];
        try { verified = channel?.Catalog() ?? []; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Offline installs still reserve every installed signed ID, including disabled plugins.
        }
        if (verified.Any(r => r.Id == candidate.Id) || rows.Any(p => !p.IsManual && p.Id == candidate.Id))
            throw new InvalidDataException("This ID belongs to a verified plugin. Use a distinct ID for the local build.");
        var installed = rows.Where(p => p.Enabled && p.Id != candidate.Id)
            .Select(DependencyRelease).OfType<PluginRelease>().ToArray();
        // Local installs never fetch a dependency implicitly. Review each service first.
        PluginGraph.Plan(installed, [candidate], [candidate]);
    }

    internal void ToggleLocal(InstalledPlugin plugin)
    {
        if (!DeveloperMode || !plugin.IsManual || !state.Plugins().Contains(plugin))
            throw new InvalidOperationException();
        if (plugin.Enabled) CheckUnused(plugin);
        else CheckLocal(ApprovedLocal(plugin)?.Release ?? throw new InvalidDataException("Import this plugin again."));
        state.Save(plugin with { Enabled = !plugin.Enabled });
    }

    private void CheckUnused(InstalledPlugin plugin)
    {
        if (state.Plugins().Where(p => p.IsManual && p.Enabled && p.Id != plugin.Id)
            .Any(p => ApprovedLocal(p) is { } local && PluginGraph.Needs(local.Release, plugin.Id)))
            throw new InvalidDataException("Disable the local plugins using this service first.");
    }

    internal void RemoveLocal(InstalledPlugin plugin, ProviderSettings settings)
    {
        if (!plugin.IsManual || !state.Plugins().Contains(plugin) || !settings.Local)
            throw new InvalidOperationException();
        CheckUnused(plugin);
        settings.Remove(plugin.Id);
        LocalStore.RemoveLocal(plugin.Id);
    }
}
