// Selects the update channel and launches the Windows installer or uninstaller.
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Daunloader.Infrastructure;
using Microsoft.Win32;

namespace Daunloader.Desktop;

public interface IAppUpdates
{
    bool InstallsInPlace => true;
    Task<AppRelease?> CheckAsync(CancellationToken cancellationToken);
    Task<Action> PrepareAsync(AppRelease release, bool approved, CancellationToken cancellationToken);
}

internal sealed class WindowsUpdates(IAppChannel feed) : IAppUpdates
{
    private static readonly Version Current = Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));

    public static string? Uninstaller
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\Daunloader_is1";
            var path = (Registry.GetValue(key, "UninstallString", null) as string)?.Trim('"');
            if (path == null || !File.Exists(path)
                || !string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                    StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(path).StartsWith("unins", StringComparison.OrdinalIgnoreCase)
                || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return path;
        }
    }

    [SupportedOSPlatform("windows")]
    public static void LaunchUninstaller()
    {
        try
        {
            var path = Uninstaller ?? throw new FileNotFoundException();
            using var process = Process.Start(new ProcessStartInfo(path)
            {
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false
            }) ?? throw new IOException();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            // The Avalonia lifetime has ended, so display the recovery path through Windows.
            _ = MessageBoxW(IntPtr.Zero,
                "Could not open the uninstaller. Open Installed apps in Windows Settings and select Daunloader.",
                "Daunloader", 0x10);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    private static readonly string? ReviewKey = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(a => a.Key == "Daunloader.TestChannelKey")?.Value;
    internal static bool IsReviewBuild => !string.IsNullOrEmpty(ReviewKey);

    public static SignedChannel? OpenTestChannel()
    {
        if (!OperatingSystem.IsWindows() || Uninstaller == null ||
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Daunloader", "ReleaseDirectory", null) is not string path)
        {
            return null;
        }

        return string.IsNullOrEmpty(ReviewKey) ? null : new SignedChannel(path, Convert.FromBase64String(ReviewKey));
    }

    private static readonly HttpClient ReleaseClient = new(new HttpClientHandler { UseCookies = false });

    public static SignedChannel? PluginChannel(UserPaths paths)
    {
        var metadata = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        var repository = metadata.SingleOrDefault(a => a.Key == "Daunloader.GitHubUrl")?.Value;
        var key = metadata.SingleOrDefault(a => a.Key == "Daunloader.UpdateKey")?.Value;
        if (string.IsNullOrEmpty(repository) || string.IsNullOrEmpty(key)) return null;
        var pin = Convert.FromBase64String(key);
        return new SignedChannel(paths.Cache, pin, new GitHubAppChannel(ReleaseClient, repository, pin));
    }

    public static IAppUpdates? Create(SignedChannel? local)
    {
        if (local != null)
        {
            return new WindowsUpdates(local);
        }

        if (!OperatingSystem.IsLinux() && Uninstaller == null)
        {
            return null;
        }

        var metadata = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        var repository = metadata.SingleOrDefault(a => a.Key == "Daunloader.GitHubUrl")?.Value;
        var key = metadata.SingleOrDefault(a => a.Key == "Daunloader.UpdateKey")?.Value;
        if (string.IsNullOrEmpty(repository) || string.IsNullOrEmpty(key)) return null;
        var publicKey = Convert.FromBase64String(key);
        if (OperatingSystem.IsLinux())
        {
            var package = LinuxUpdates.Detect(Environment.GetEnvironmentVariable("APPIMAGE"), Environment.ProcessPath);
            return package == null ? null : new LinuxUpdates(
                new GitHubAppChannel(ReleaseClient, repository, publicKey, package.Value), App.Profile);
        }
        return new WindowsUpdates(new GitHubAppChannel(ReleaseClient, repository, publicKey));
    }

    public Task<AppRelease?> CheckAsync(CancellationToken cancellationToken) => feed.CheckAsync(Current, cancellationToken);

    public async Task<Action> PrepareAsync(AppRelease release, bool approved, CancellationToken cancellationToken)
    {
        if (Uninstaller == null)
        {
            throw new InvalidOperationException("An installed Windows copy is required.");
        }

        var stage = Path.Combine(AppContext.BaseDirectory, "Updates");
        var path = await feed.StageAsync(release, Current, stage, approved, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return () =>
        {
            var start = new ProcessStartInfo(path) { UseShellExecute = false };
            start.ArgumentList.Add("/SILENT");
            start.ArgumentList.Add("/SP-");
            start.ArgumentList.Add("/NORESTART");
            start.ArgumentList.Add("/UPDATE=1");
            start.ArgumentList.Add("/DIR=" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            using var setup = Process.Start(start) ?? throw new IOException("Could not start setup.");
        };
    }
}
