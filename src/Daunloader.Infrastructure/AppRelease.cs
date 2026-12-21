// Checks for a newer app release and verifies the installer before staging it.
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Daunloader.Infrastructure;

public enum AppPackage { Windows, AppImage, Debian }

public sealed record AppRelease(string Id, string Version, string Notes, string Sha256, long Size)
{
    [JsonIgnore]
    public AppPackage Package => Id switch
    {
        "Daunloader" => AppPackage.Windows,
        "Daunloader.Linux.AppImage" => AppPackage.AppImage,
        "Daunloader.Linux.Debian" => AppPackage.Debian,
        _ => throw new InvalidDataException("Unknown application package.")
    };

    [JsonIgnore]
    public string FileName => Package switch
    {
        AppPackage.AppImage => $"Daunloader-{Version}-x86_64.AppImage",
        AppPackage.Debian => $"daunloader_{Version}_amd64.deb",
        _ => $"Daunloader-{Version}-Setup.exe"
    };
}

public interface IAppChannel
{
    Task<AppRelease?> CheckAsync(Version current, CancellationToken cancellationToken);
    Task<string> StageAsync(AppRelease release, Version current, string destination, bool approved, CancellationToken cancellationToken);
}

public sealed partial class SignedChannel : IAppChannel
{
    public Task<AppRelease?> CheckAsync(Version current, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CheckForUpdate(current));
    }

    public AppRelease? CheckForUpdate(Version current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return ValidateApp(Read<AppRelease>("app.json"), current);
    }

    internal static AppRelease? ValidateApp(AppRelease release, Version current, AppPackage expected = AppPackage.Windows)
    {
        if (release.Package != expected || release.Size is <= 0 or > 536870912)
        {
            throw new InvalidDataException("Unexpected application or package size.");
        }

        ValidateRelease(release.Version, release.Notes, release.Sha256);
        return Version.Parse(release.Version) > current ? release : null;
    }

    public async Task<string> StageAsync(AppRelease release, Version current, string destination,
        bool approved, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!approved)
        {
            throw new UnauthorizedAccessException("Update requires explicit approval.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (CheckForUpdate(current) != release)
        {
            throw new InvalidDataException("The update changed. Review the new release first.");
        }

        await using var source = File.OpenRead(Path.Combine(directory, release.FileName));
        return await StageVerifiedAsync(release, destination, source, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> StageVerifiedAsync(AppRelease release, string destination, Stream source,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(destination, release.FileName);
        Directory.CreateDirectory(destination);
        var temporary = Path.Combine(destination, Path.GetRandomFileName());
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + count > release.Size)
                    {
                        throw new InvalidDataException("The update exceeds its signed size.");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                }

                output.Position = 0;
                var hash = await SHA256.HashDataAsync(output, cancellationToken).ConfigureAwait(false);
                if (output.Length != release.Size || Convert.ToHexString(hash) != release.Sha256)
                {
                    throw new InvalidDataException("The update failed integrity verification.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
