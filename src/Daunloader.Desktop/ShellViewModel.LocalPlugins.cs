// Coordinate explicit local trust decisions with the inventory and provider lifetime.
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    private readonly ProviderSettings? localSettings;
    public bool SupportsLocalPlugins => localSettings != null;
    public bool DeveloperMode => SupportsLocalPlugins && installer?.DeveloperMode == true;
    public string DeveloperAction => DeveloperMode ? "Turn off" : "Enable";
    public IReadOnlyList<PluginRow> LocalRows => AllRows.Where(r => r.Plugin.IsManual).ToArray();
    public string? LocalStatus { get; private set; }

    internal void SetDeveloperMode(bool enabled, bool consent) =>
        ChangeLocal(host => host.SetDeveloperMode(enabled, consent));

    internal void ToggleLocal(PluginRow row) => ChangeLocal(host => host.ToggleLocal(row.Plugin));
    internal void RemoveLocal(PluginRow row) => ChangeLocal(host => host.RemoveLocal(row.Plugin, StoreFor(row.Plugin)));
    internal void InstallLocal(LocalPluginReview review, string confirmedFingerprint) =>
        ChangeLocal(host => host.InstallLocal(review, confirmedFingerprint));

    internal async Task<LocalPluginReview?> ReviewLocalAsync(string path, bool isFolder, string? expectedId)
    {
        if (!DeveloperMode || IsChecking || installer == null) return null;
        var token = WorkToken;
        SetUpdateStatus("Checking local plugin…", checking: true);
        try
        {
            LocalMessage(null);
            var review = await Task.Run(() => installer.ReviewLocal(path, isFolder, expectedId), token);
            if (!token.IsCancellationRequested) return review;
        }
        catch (InvalidDataException ex) { LocalMessage(ex.Message); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LocalMessage("Could not read the plugin. Check the manifest and DLLs, then try again.");
        }
        finally { SetUpdateStatus(null); }
        return null;
    }

    private void ChangeLocal(Action<CatalogInstaller> change)
    {
        if (IsChecking || installer == null || !SupportsLocalPlugins) return;
        try
        {
            LocalMessage(null);
            change(installer);
            Notify(nameof(DeveloperMode), nameof(DeveloperAction));
            RefreshInventory();
        }
        catch (InvalidDataException ex) { LocalMessage(ex.Message); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LocalMessage("Could not apply the local plugin change. Check your profile and try again.");
        }
    }

    internal void LocalMessage(string? message)
    {
        LocalStatus = message;
        Notify(nameof(LocalStatus));
    }
}
