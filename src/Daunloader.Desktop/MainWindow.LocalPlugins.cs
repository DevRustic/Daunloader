// File selection and trust prompts stay in the host.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private async void ChangeDeveloperMode(object? sender, RoutedEventArgs e)
    {
        if (model.IsChecking) return;
        if (model.DeveloperMode)
        {
            model.SetDeveloperMode(false, consent: false);
            return;
        }
        var dialog = new ReleaseDialog("Enable developer mode?",
            "Local plugins run privileged code. Daunloader cannot verify their publishers. A malicious plugin can put your data at risk.\n\n" +
            "Enabled copies will run when Daunloader starts. Turning this mode off disables every local plugin.",
            "Only import code you trust.", "Enable", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) == ReleaseChoice.Approve)
            model.SetDeveloperMode(true, consent: true);
    }

    private async void PickLocalPlugin(object? sender, RoutedEventArgs e)
    {
        if (model.IsChecking || !model.DeveloperMode) return;
        try
        {
            var folder = sender == AddLocalFolder;
            IReadOnlyList<IStorageItem> selection = folder
                ? await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Choose a build folder containing manifest.json and the compiled DLLs"
                })
                : await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Choose a local plugin package",
                    FileTypeFilter = [new FilePickerFileType("Plugin ZIP") { Patterns = ["*.zip"] }]
                });
            if (selection.Count == 0) return;
            using var item = selection[0];
            if (item.TryGetLocalPath() is { } path) await ReviewLocalPluginAsync(path, folder);
            else model.LocalMessage("Choose a file or folder on this computer.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            model.LocalMessage("Could not open the local plugin. Check your file access and try again.");
        }
    }

    private async void ReloadLocalPlugin(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PluginRow { LocalPath: { } path } row })
            await ReviewLocalPluginAsync(path, row.IsFolder, row.Plugin.Id);
    }

    internal async Task ReviewLocalPluginAsync(string path, bool folder, string? expectedId = null)
    {
        var review = await model.ReviewLocalAsync(path, folder, expectedId);
        if (review == null) return;
        var release = review.Release;
        var previous = model.LocalRows.FirstOrDefault(row => row.Plugin.Id == release.Id);
        var change = previous == null ? "" : previous.Release?.Sha256 == release.Sha256
            ? "Same files as the approved copy.\n" : "Replaces your local copy and uses its saved settings.\n";
        var dependencies = string.Join("", release.Access!.Requires.Select(need =>
            $"\n{(need.Optional ? "Optional" : "Required")} service · {need.Id} ≥ {need.Minimum}" +
            (need.Before == null ? "" : $" and < {need.Before}")));
        var details = $"{change}{release.Id}   ·   v{release.Version}   ·   API {release.ApiVersion}\n" +
            $"{(release.Access.Service ? "Service" : "Provider")} · {PluginGraph.Permissions(release)}{dependencies}\n\n" +
            $"Publisher (unverified) · {release.Publisher}\n{review.Path}\n\nPackage fingerprint (SHA-256)\n{release.Sha256}";
        var dialog = new ReleaseDialog("Run this unsigned plugin?", details,
            "Trust only code you know. Enabled copies run at startup.", "Trust and run", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) == ReleaseChoice.Approve)
            model.InstallLocal(review, release.Sha256);
    }

    private void ToggleLocalPlugin(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PluginRow row }) model.ToggleLocal(row);
    }

    private async void RemoveLocalPlugin(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PluginRow row }) return;
        var dialog = new ReleaseDialog("Remove local plugin?",
            $"This deletes the approved copy of {row.Plugin.Id}, its saved settings and credentials. The original files stay in place.",
            "", "Remove", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) == ReleaseChoice.Approve) model.RemoveLocal(row);
    }
}
