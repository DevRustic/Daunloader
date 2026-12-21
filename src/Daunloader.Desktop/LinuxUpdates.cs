// Verify Linux packages in the user profile and let the desktop handle installation.
using System.Diagnostics;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

internal sealed class LinuxUpdates(IAppChannel feed, UserPaths paths) : IAppUpdates
{
    private static readonly Version Current = Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));
    public bool InstallsInPlace => false;
    internal static AppPackage? Detect(string? image, string? executable) =>
        executable == "/usr/lib/daunloader/Daunloader" ? AppPackage.Debian :
        image?.StartsWith('/') == true ? AppPackage.AppImage : null;

    public Task<AppRelease?> CheckAsync(CancellationToken cancellationToken) => feed.CheckAsync(Current, cancellationToken);

    public async Task<Action> PrepareAsync(AppRelease release, bool approved, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || release.Package == AppPackage.Windows) throw new PlatformNotSupportedException();
        var directory = Path.Combine(paths.Cache, "Updates", release.Version);
        var file = await feed.StageAsync(release, Current, directory, approved, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (release.Package == AppPackage.AppImage)
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return () =>
        {
            using var viewer = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        };
    }
}
