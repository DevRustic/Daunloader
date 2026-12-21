// Confirms torrent files and magnet links before opening the chosen client.
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private async void PickTorrent(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a torrent file",
            FileTypeFilter = [new FilePickerFileType("Torrent files") { Patterns = ["*.torrent"] }]
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } file)
        {
            await OfferTorrentAsync(file);
        }
    }

    private async void PickClient(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an installed torrent client",
            FileTypeFilter = OperatingSystem.IsWindows()
                ? [new FilePickerFileType("Applications") { Patterns = ["*.exe"] }] : null
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } file)
        {
            if (TorrentLauncher.IsClient(file))
            {
                model.SelectClient(file);
            }
            else
            {
                model.Report("Choose a local torrent client application.");
            }
        }
    }

    private void DefaultClient(object? sender, RoutedEventArgs e) => model.SelectClient(null);

    private async Task OfferTorrentAsync(string value, bool fromSearch = false)
    {
        if (TorrentTarget.Parse(value) is not { } target)
        {
            model.Report("Enter a valid BitTorrent magnet link or choose a local .torrent file.");
            return;
        }

        if (!target.IsMagnet && !File.Exists(target.Value))
        {
            model.Report("The torrent file could not be found. Check its location.");
            return;
        }

        var client = model.Preferences.TorrentClient;
        var title = target.IsMagnet ? "Open magnet link?" : "Open torrent file?";
        var notes = target.IsMagnet ? target.Label : target.Value;
        var dialog = new ReleaseDialog(title, $"{notes}\n\nTorrent client · {client ?? "System default"}",
            "The external client manages this torrent and may upload data to peers. It can keep running after Daunloader closes.",
            "Open in client", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) != ReleaseChoice.Approve)
        {
            return;
        }

        LaunchTorrent(target, client, fromSearch);
    }

    private void LaunchTorrent(TorrentTarget target, string? client, bool fromSearch)
    {
        try
        {
            torrents.Open(target, client);
            if (fromSearch)
            {
                model.Query = null;
            }

            model.Report("Sent to the external torrent handler. Manage the transfer in your client.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException)
        {
            model.Report("Could not open the torrent. Check the file or choose a torrent client in Settings.");
        }
    }
}
