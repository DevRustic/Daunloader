// Opens a magnet link or torrent file in the selected client.
using System.Diagnostics;
using Daunloader.Core;

namespace Daunloader.Infrastructure;

public interface ITorrentLauncher
{
    void Open(TorrentTarget target, string? client);
}

public sealed class TorrentLauncher : ITorrentLauncher
{
    public static bool IsClient(string path) => TorrentTarget.IsLocalPath(path) && File.Exists(path) &&
        (!OperatingSystem.IsWindows() || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) &&
        !string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    public static ProcessStartInfo StartInfo(TorrentTarget target, string? client)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsMagnet && !File.Exists(target.Value))
        {
            throw new FileNotFoundException("Torrent file is unavailable.");
        }

        if (client == null)
        {
            return new ProcessStartInfo(target.Value) { UseShellExecute = true, Verb = "open" };
        }

        if (!IsClient(client))
        {
            throw new InvalidOperationException("Select an installed torrent client.");
        }

        var start = new ProcessStartInfo(client) { UseShellExecute = false };
        start.ArgumentList.Add(target.Value);
        return start;
    }

    public void Open(TorrentTarget target, string? client)
    {
        using var process = Process.Start(StartInfo(target, client));
    }
}
