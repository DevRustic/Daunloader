// Starts one desktop instance and restores the existing window on a second launch.
using Avalonia;

namespace Daunloader.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        using var instance = new Mutex(true, "Daunloader.App", out var first);
        if (!first)
        {
            if (OperatingSystem.IsWindows()) WindowsShell.RequestRestore();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
        {
            try
            {
                new Daunloader.Infrastructure.RecoveryLog(Daunloader.Infrastructure.UserPaths.Current())
                    .Record(Daunloader.Infrastructure.LogEvent.UnhandledError);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Preserve the original failure even if the profile is unavailable.
            }
        };

        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
        var exitCode = builder.StartWithClassicDesktopLifetime(args);
        if (OperatingSystem.IsWindows() && builder.Instance is App { UninstallOnExit: true })
        {
            // Only launch the registered uninstaller after the UI loop has returned.
            WindowsUpdates.LaunchUninstaller();
        }

        // The desktop lifetime has already drained the queue and closed the database.
        // A foreground thread owned by a platform component must not keep the installation locked.
        Environment.Exit(exitCode);
    }
}
