// Handles settings backups, download column choices and navigation shortcuts.
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    public bool ShowSpeed
    {
        get => preferences.ShowSpeed;
        set => Update(preferences with { ShowSpeed = value });
    }

    public bool ShowEta
    {
        get => preferences.ShowEta;
        set => Update(preferences with { ShowEta = value });
    }

    public void ApplyBackup(Preferences imported)
    {
        Update(imported);
        LoadDashboardOrder();
        Notify(nameof(CustomColor), nameof(ClientLabel), nameof(CustomClient));
    }
}

public sealed partial class MainWindow
{
    private static readonly FilePickerFileType BackupFile = new("Daunloader settings") { Patterns = ["*.json"] };

    private async void ExportSettings(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export settings",
                SuggestedFileName = "Daunloader-settings.json",
                DefaultExtension = "json",
                FileTypeChoices = [BackupFile],
                ShowOverwritePrompt = true
            });
            if (file != null)
            {
                await using var stream = await file.OpenWriteAsync();
                stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                var local = BackupLocal.IsChecked == true;
                await writer.WriteAsync(JsonPreferences.Export(model.Preferences, local, Startup.IsVisible ? Startup.IsChecked : null));
                model.Report("Settings exported.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            model.Report("Could not save the backup. Choose a writable location.");
        }
    }

    private async void ImportSettings(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import settings",
                FileTypeFilter = [BackupFile]
            });
            if (files.Count == 0)
            {
                return;
            }

            using var reader = new StreamReader(await files[0].OpenReadAsync());
            var buffer = new char[65537];
            var count = await reader.ReadBlockAsync(buffer);
            var (imported, local, startup) = JsonPreferences.Preview(new string(buffer, 0, count), model.Preferences);
            static string OnOff(bool enabled) => enabled ? "On" : "Off";
            var notes = $"Automatic updates at startup · {model.AutoInstallOptions[(int)imported.AutoInstall]}\n" +
                $"Clipboard recognition · {OnOff(imported.MonitorClipboard)}\n" +
                $"Automatic extraction · {OnOff(imported.AutoExtract)}\n" +
                $"Delete archives after extraction · {OnOff(imported.CleanArchives)}\n" +
                $"History retention · {model.RetentionOptions[imported.RetentionIndex]}\n" +
                $"Close to tray · {OnOff(imported.CloseToTray)}";
            if (local)
            {
                notes += $"\nDownload folder · {imported.DownloadDirectory ?? "Default"}\nTorrent client · {imported.TorrentClient ?? "System default"}";
                if (startup.HasValue && Startup.IsVisible)
                {
                    notes += $"\nStart at sign-in · {OnOff(startup.Value)}";
                }
            }

            var enablingUpdates = imported.AutoInstall > model.Preferences.AutoInstall;
            var confirm = new ReleaseDialog("Apply saved preferences?", notes,
                local ? "Review the local folder and client before applying these settings."
                    : "Your local folder, torrent client and sign-in setting will stay as they are.",
                enablingUpdates ? "Apply and enable automatic updates" : "Apply", false);
            if (await ShowThemedAsync<ReleaseChoice>(confirm) == ReleaseChoice.Approve)
            {
                model.ApplyBackup(imported);
                if (!model.HasFeedback && startup.HasValue && Startup.IsVisible && Startup.IsChecked != startup)
                {
                    Startup.IsChecked = startup;
                    ChangeStartup(this, new RoutedEventArgs());
                }

                if (!model.HasFeedback)
                {
                    model.Report("Settings imported.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Text.Json.JsonException or NotSupportedException)
        {
            model.Report(ex.Message == "Local paths unavailable."
                ? "The saved download folder or torrent client is unavailable on this computer."
                : "Could not read this settings backup. Check its format and version.");
        }
    }

    private bool Shortcut(Key key)
    {
        switch (key)
        {
            case Key.D1:
            case Key.D2:
            case Key.OemComma:
                model.Navigate(key == Key.D1 ? Page.Dashboard : key == Key.D2 ? Page.Downloads : Page.Settings);
                Body.ScrollToHome();
                break;
            case Key.F:
                model.Navigate(Page.Downloads);
                Body.ScrollToHome();
                FindDownloads.Focus();
                FindDownloads.SelectAll();
                break;
            case Key.L:
                model.Navigate(Page.Downloads);
                AddLinksClick(this, new RoutedEventArgs());
                break;
            default:
                return false;
        }

        return true;
    }
}
