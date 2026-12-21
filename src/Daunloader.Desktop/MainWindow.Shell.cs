// Connects the window to the tray, taskbar and clipboard.
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daunloader.Core;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private WindowsShell? shell;
    private bool inSearch;
    private int searchRevision;
    private bool lastActive;
    private IReadOnlyList<DownloadJob> observed = [];

    private void AttachShell(object? sender, EventArgs e)
    {
        Opened -= AttachShell;
        if (OperatingSystem.IsWindows() && this.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle)
        {
            shell = new WindowsShell(this, handle.Handle);
            DesktopOptions.IsVisible = true;
            Startup.IsVisible = WindowsUpdates.Uninstaller != null;
            Startup.IsChecked = WindowsShell.StartsAtLogin;
            observed = model.Jobs;
            UpdateShell();
        }
    }

    private void ChangeStartup(object? sender, RoutedEventArgs e)
    {
        if (OperatingSystem.IsWindows() && shell != null && WindowsUpdates.Uninstaller != null)
        {
            try
            {
                WindowsShell.SetStartup(Startup.IsChecked == true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Startup.IsChecked = WindowsShell.StartsAtLogin;
                model.Report("Windows could not change the startup setting.");
            }
        }
    }

    private void UpdateShell()
    {
        if (!OperatingSystem.IsWindows() || shell == null)
        {
            return;
        }

        var tray = shell.SetTray(model.Tray || model.Notifications);
        if (tray && model.Tray && model.MinimizeToTray && WindowState == WindowState.Minimized && IsVisible && !model.IsChecking)
        {
            Hide();
        }

        if (!ReferenceEquals(model.Jobs, observed))
        {
            if (model.Notifications)
            {
                foreach (var message in ShellViewModel.DownloadNotifications(observed, model.Jobs))
                    shell.Notify(message);
            }

            observed = model.Jobs;
        }

        if (model.Active > 0 || lastActive)
        {
            shell.Progress(model.TaskPercent);
            lastActive = model.Active > 0;
        }
    }

    private void ShowRecentOnClick(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Avalonia.Visual source && (source == ClearSearch || ClearSearch.IsVisualAncestorOf(source))) return;
        if (e.GetCurrentPoint(Search).Properties.IsLeftButtonPressed) model.ShowRecentSearches();
    }

    private async void OnSearchFocus(object? sender, RoutedEventArgs e)
    {
        if (!Search.IsFocused || inSearch) return;
        inSearch = true;
        model.ShowRecentSearches();
        if (!model.MonitorClipboard || !string.IsNullOrWhiteSpace(model.Query) || Clipboard == null) return;

        // Ignore a delayed clipboard read after an edit or a new focus visit.
        var revision = ++searchRevision;
        try
        {
            var text = (await Clipboard.TryGetTextAsync())?.Trim();
            if (revision == searchRevision && IsVisible && Search.IsFocused && model.RecognizeLink(text))
                Search.SelectAll();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Keep normal search available if the clipboard is busy.
        }
    }
}
