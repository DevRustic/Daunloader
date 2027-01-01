// Handles update prompts, plugin management and the uninstall command.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private async void OnStartupCheck(object? sender, EventArgs e)
    {
        Opened -= OnStartupCheck;
        if (model.Updates != null)
        {
            await CheckAsync(startup: true);
        }
        else await RefreshCatalogAsync();
    }

    private async void RefreshPlugins(object? sender, RoutedEventArgs e) => await RefreshCatalogAsync();

    private async Task RefreshCatalogAsync()
    {
        if (model.IsChecking) return;
        model.SetUpdateStatus("Checking plugins…", checking: true);
        try { await model.RefreshPluginsAsync(); }
        finally { model.SetUpdateStatus(null); }
    }

    private async void CheckUpdates(object? sender, RoutedEventArgs e) => await CheckAsync(startup: false);

    private async Task CheckAsync(bool startup)
    {
        if (model.IsChecking || managingFiles)
        {
            return;
        }

        var visit = model.SettingsVisit;
        var auto = startup && !model.ManualPackageUpdates ? model.Preferences.AutoInstall : StartupInstallMode.Off;
        void Finish(string status) => model.SetUpdateStatus(
            !startup && model.Settings && visit == model.SettingsVisit ? status : null);

        model.SetUpdateStatus("Checking…", checking: true);
        try
        {
            if (!startup)
            {
                await Task.Delay(400);
                if (visit != model.SettingsVisit)
                {
                    model.SetUpdateStatus(null);
                    return;
                }
            }

            if (model.Updates == null)
            {
                Finish("Updates unavailable");
                return;
            }

            var catalogChecked = await model.RefreshPluginsAsync();
            var pluginUpdate = catalogChecked && model.PluginUpdateAvailable;
            AppRelease? release;
            try
            {
                release = await model.Updates.CheckAsync(model.WorkToken);
            }
            catch (Exception ex) when (pluginUpdate && ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // A missing app feed must not hide independently verified plugin updates.
                release = null;
            }

            if (release == null && !pluginUpdate)
            {
                Finish(catalogChecked ? "Up to date" : "App up to date · Plugins unavailable");
                return;
            }

            if (auto != StartupInstallMode.Off)
            {
                // The installer starts the updated app. Let that version read the latest plugin API.
                if (model.PreviousUpdateFailed)
                {
                    Finish("Previous update failed");
                    return;
                }
                if (!CanAutoInstall(auto))
                {
                    DeferAutomaticUpdate();
                    return;
                }
                if (release != null)
                {
                    await ApplyAppUpdateAsync(model.Updates, release, auto);
                    return;
                }

                if (auto == StartupInstallMode.AppAndPlugins)
                {
                    var plan = model.PlanAutomaticUpdates();
                    if (plan.Length > 0)
                    {
                        model.SetUpdateStatus(null);
                        await model.InstallAsync(plan, approved: true, () => CanAutoInstall(auto));
                        if (!CanAutoInstall(auto))
                        {
                            DeferAutomaticUpdate();
                            return;
                        }
                        if (model.PluginUpdates.Any(plan.Contains))
                        {
                            model.Report(model.PluginUpdateStatus ?? "Some plugin updates failed. Open Plugins to retry.");
                            return;
                        }
                        if (!model.PluginUpdateAvailable) return;
                        model.SetUpdateStatus("Checking…", checking: true);
                    }
                    if (!model.ShowUpdatePrompts) model.Report("Some plugins need your approval. Review updates in Plugins.");
                }
            }

            var heading = release == null ? "Plugin updates available" : $"Daunloader {release.Version} is available";
            if (startup && !model.ShowUpdatePrompts)
            {
                Finish("Update available");
                return;
            }

            var manual = release != null && model.ManualPackageUpdates;
            var notice = manual ? "The verified package will open in your file manager."
                : release != null && model.Active + model.Queued > 0
                ? "Active downloads will pause. You can resume them after the update."
                : string.Empty;
            var pluginNotes = string.Join("\n\n", model.PluginUpdates
                .Select(row => $"{row.Release.DisplayName} {row.Release.Version}\n{row.Release.Notes}"));
            var dialog = new ReleaseDialog(heading, release?.Notes ?? pluginNotes,
                notice, release == null ? "Review plugins" : manual ? "Download" : "Update now", model.ShowUpdatePrompts);
            var choice = await ShowThemedAsync<ReleaseChoice>(dialog);
            if (choice != ReleaseChoice.Approve)
            {
                if (choice == ReleaseChoice.Suppress)
                {
                    model.ShowUpdatePrompts = false;
                }

                Finish("Update available");
                return;
            }

            if (release == null)
            {
                Finish("Update available");
                model.Navigate(Page.Plugins);
                Body.ScrollToHome();
                return;
            }

            model.Navigate(Page.Settings);
            await ApplyAppUpdateAsync(model.Updates, release, StartupInstallMode.Off);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            model.Log?.Record(LogEvent.UpdateFailed);
            exiting = false;
            model.SetUpdateStatus("Update unavailable · Retry");
            if (auto != StartupInstallMode.Off) model.Report("Automatic update failed. Check for updates in Settings to retry.");
        }
    }

    private bool CanAutoInstall(StartupInstallMode requested) =>
        requested == model.Preferences.AutoInstall && model.Active + model.Queued == 0 &&
        !managingFiles && !prompting && !exiting && OwnedWindows.Count == 0;

    private void DeferAutomaticUpdate()
    {
        model.SetUpdateStatus(null);
        model.Report("Update postponed. Check for updates in Settings when you’re ready.");
    }

    private async Task ApplyAppUpdateAsync(IAppUpdates updates, AppRelease release, StartupInstallMode auto)
    {
        var automatic = auto != StartupInstallMode.Off;
        if (automatic) model.Report($"Installing Daunloader {release.Version}…");
        model.SetUpdateStatus("Verifying update…", checking: true);
        var schedule = await updates.PrepareAsync(release, true, model.WorkToken);
        if (!updates.InstallsInPlace)
        {
            model.SetUpdateStatus("Package verified");
            model.Report(release.Package == AppPackage.Debian
                ? $"Open {release.FileName} with your package installer."
                : $"Move {release.FileName} to your applications folder, then launch it.");
            schedule();
            return;
        }
        if (automatic && !CanAutoInstall(auto))
        {
            DeferAutomaticUpdate();
            return;
        }
        exiting = model.RequestExit(confirmed: !automatic, () =>
        {
            model.Log?.Stage(Version.Parse(release.Version));
            schedule();
        });
        if (exiting) Close();
        else DeferAutomaticUpdate();
    }

    private void OpenDiagnostics(object? sender, RoutedEventArgs e) => OpenFolder(model.Log?.DirectoryPath);

    private async void Uninstall(object? sender, RoutedEventArgs e)
    {
        if (model.IsChecking || managingFiles || requestUninstall == null || prompting)
        {
            return;
        }

        var dialog = new ReleaseDialog("Close Daunloader and open the uninstaller?",
            "You can choose whether to keep your settings, plugins and history.",
            model.Active + model.Queued > 0 ? "Active downloads will pause." : string.Empty, "Continue", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) != ReleaseChoice.Approve)
        {
            return;
        }

        try
        {
            // Let the modal window finish its pointer release and tear down before closing its owner.
            prompting = true;
            await Dispatcher.UIThread.InvokeAsync(() => CloseAfterConfirmation(requestUninstall),
                DispatcherPriority.Background);
        }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            model.Report("Could not save progress. Please try uninstalling again.");
        }
        finally
        {
            prompting = false;
        }
    }

    private async void PluginInfo(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var (release, name, version) = button.DataContext switch
        {
            PluginRow row => (row.Release, row.Name, row.Plugin.Version),
            CatalogRow row => (row.Release, row.Release.DisplayName, row.Release.Version),
            _ => (null, null, null)
        };
        if (name == null) return;
        var help = button.Classes.Contains("help");
        var title = help ? $"{name} help" : $"{name} v{version} · Changelog";
        var text = help ? release?.Help ?? "This plugin has no built-in help."
            : release?.Changelog ?? release?.Notes ?? "No changes were recorded for this version.";
        await ShowThemedAsync<ReleaseChoice>(new ReleaseDialog(title, text));
    }

    private async void InstallPlugin(object? sender, RoutedEventArgs e)
    {
        if (model.IsChecking || sender is not Button button) return;
        var row = button.DataContext is PluginRow plugin ? plugin.Repair : button.DataContext as CatalogRow;
        if (row is { CanInstall: true }) await ReviewPluginsAsync([row], row.ActionLabel);
    }

    private async void UpdateAllPlugins(object? sender, RoutedEventArgs e)
    {
        if (!model.IsChecking && model.PluginUpdates.Count > 0)
            await ReviewPluginsAsync(model.PluginUpdates, "Update all");
    }

    private async Task ReviewPluginsAsync(IReadOnlyList<CatalogRow> requested, string action)
    {
        var plan = model.PlanPlugins(requested);
        if (plan.Length == 0) return;
        var details = string.Join("\n\n", plan.Select(row =>
        {
            var previous = row.Installed == null || row.Repair ? "" : $"v{row.Installed.Version} → ";
            var type = row.Release.Access?.Service == true ? " · Shared dependency" : "";
            return $"{row.Release.DisplayName}   {previous}v{row.Release.Version}{type}\n{PluginGraph.Permissions(row.Release)}\n{row.Release.Notes}";
        }));
        var title = requested.Count == 1 ? $"{requested[0].ActionLabel} {requested[0].Release.DisplayName}?" : $"Update {requested.Count} plugins?";
        var dialog = new ReleaseDialog(title, details, "Review the permissions for each plugin.", action, false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) == ReleaseChoice.Approve)
            await model.InstallAsync(plan, approved: true);
    }

    private async void DependencyUsers(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PluginRow row })
            await ShowThemedAsync<ReleaseChoice>(new ReleaseDialog($"Plugins using {row.Name}", string.Join("\n", row.Users)));
    }

    private async void RemovePlugin(object? sender, RoutedEventArgs e)
    {
        if (model.IsChecking || sender is not Button { DataContext: PluginRow row }) return;
        var dialog = new ReleaseDialog($"Remove {row.Name}?", "This deletes the plugin and its saved settings and credentials.",
            "", "Remove", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) == ReleaseChoice.Approve) model.RemovePlugin(row);
    }

    private void TogglePlugin(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { DataContext: PluginRow row })
        {
            try
            {
                model.TogglePlugin(row.Plugin);
            }
            catch (SqliteException)
            {
                model.RefreshCatalog();
                model.CatalogError("Could not save plugin preferences.");
            }
        }
    }
}
