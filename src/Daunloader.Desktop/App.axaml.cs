// Opens the user profile and connects the main window to its services.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

public sealed partial class App : Application
{
    // Choose storage from the build itself, even when the review feed is offline or unregistered.
    internal static UserPaths Profile => UserPaths.Current(WindowsUpdates.IsReviewBuild);
    internal bool UninstallOnExit { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    internal static ShellViewModel CreateModel()
    {
        var paths = Profile;
        var state = new SqliteStateStore(paths);
        var channel = WindowsUpdates.OpenTestChannel();
        var preferences = new JsonPreferences(paths);
        var plugins = channel ?? WindowsUpdates.PluginChannel(paths);
        InstallBrowser(paths);
        return new ShellViewModel(state, preferences, plugins, paths,
            WindowsUpdates.Create(channel), enableTransfers: true);
    }

#if WINDOWS_WEBVIEW
    private static HiddenBrowser? embedded;
#endif

    private static void InstallBrowser(UserPaths paths)
    {
#if WINDOWS_WEBVIEW
        if (HostBrowser.Available) return;
        // Retry cleanup after a crash or forced shutdown.
        if (!BrowserData.Clear(paths)) new RecoveryLog(paths).Record(LogEvent.BrowserCleanupFailed);
        HostBrowser.Install(embedded = new HiddenBrowser(paths.Cache));
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Exit += (_, _) =>
            {
                HostBrowser.Install(null);
                embedded = null;
                if (!BrowserData.ClearAfterCloseAsync(paths).GetAwaiter().GetResult())
                    new RecoveryLog(paths).Record(LogEvent.BrowserCleanupFailed);
            };
#endif
    }

    internal static async Task<string> ClearBrowserAsync(UserPaths paths)
    {
#if WINDOWS_WEBVIEW
        if (embedded?.Busy == true) return "Wait for the current browser request to finish.";
        HostBrowser.Install(null);
        embedded = null;
#endif
        var cleared = await Task.Run(() => BrowserData.ClearAfterCloseAsync(paths));
#if WINDOWS_WEBVIEW
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow })
            HostBrowser.Install(embedded = new HiddenBrowser(paths.Cache));
#endif
        return cleared ? "Browser data cleared." : "Some browser files are in use. Daunloader will retry on exit.";
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            try
            {
                Action? requestUninstall = WindowsUpdates.Uninstaller == null ? null : () => UninstallOnExit = true;
                desktop.MainWindow = new MainWindow(CreateModel(), requestUninstall);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException)
            {
                desktop.MainWindow = new Window
                {
                    Title = "Daunloader",
                    Width = 440,
                    Height = 180,
                    Content = new TextBlock
                    {
                        Margin = new Thickness(24),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Text = $"Could not open local data. Check the Daunloader application data folder.\n\n{ex.Message}"
                    }
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
