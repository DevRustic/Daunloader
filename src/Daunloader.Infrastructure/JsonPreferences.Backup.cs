// Exports settings and previews how a backup would change the current profile.
using System.Text.Json;
using Daunloader.Core;

namespace Daunloader.Infrastructure;

public sealed partial class JsonPreferences
{
    private sealed record Backup(int Format, Preferences Settings, bool Local = false, bool? Startup = null);

    public static string Export(Preferences value, bool includeLocal = false, bool? startup = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var saved = includeLocal ? value : value with { DownloadDirectory = null, TorrentClient = null };
        return JsonSerializer.Serialize(new Backup(3, saved, includeLocal, includeLocal ? startup : null), Options);
    }

    public static Preferences Import(string json, Preferences current) => Preview(json, current).Settings;

    public static (Preferences Settings, bool Local, bool? Startup) Preview(string json, Preferences current)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(current);
        if (json.Length > 65536 || JsonSerializer.Deserialize<Backup>(json, Options) is not { Format: 1 or 2 or 3, Settings: { } value } backup)
        {
            throw new InvalidDataException("Unsupported backup format.");
        }

        Validate(value);
        if (backup.Format < 3) value = value with { AutoInstall = current.AutoInstall };
        if (backup.Format == 1)
        {
            // Version 1 saved placeholders for these options. Keep the user's active values.
            value = value with
            {
                MonitorClipboard = current.MonitorClipboard,
                CleanArchives = current.CleanArchives,
                AutoExtract = current.AutoExtract,
                RetentionIndex = current.RetentionIndex,
                AutoRefresh = current.AutoRefresh,
                CloseToTray = current.CloseToTray && value.Tray
            };
        }

        if (backup.Format >= 2 && backup.Local)
        {
            if (value.DownloadDirectory is { } folder && (!TorrentTarget.IsLocalPath(folder) || !Directory.Exists(folder))
                || value.TorrentClient is { } client && !TorrentLauncher.IsClient(client))
            {
                throw new InvalidDataException("Local paths unavailable.");
            }

            return (value, true, backup.Startup);
        }

        return (value with { DownloadDirectory = current.DownloadDirectory, TorrentClient = current.TorrentClient }, false, null);
    }

    private static void Validate(Preferences value)
    {
        if (!Enum.IsDefined(value.AutoInstall) || value.CustomColor is not { Length: 7 } color || color[0] != '#' || !color.Skip(1).All(Uri.IsHexDigit)
            || value.SpeedIndex is < 0 or > 8 || value.MaxTransfers is < 1 or > Preferences.MaximumTransfers
            || value.StartHour is < 0 or > 23 || value.EndHour is < 0 or > 23 || value.RetryCount is < 0 or > 5
            || value.FolderRule is < 0 or > 2 || value.RetentionIndex is < 0 or > 4
            || value.DashboardOrder is { Count: > 4 } || value.SourceLimit is < 1 or > Preferences.MaximumSources
            || value.SourceOrder is { Count: > 512 }
            || value.MetadataOrder is { Count: > 128 }
            || value.MetadataOrder?.Any(id => id is not { Length: > 0 and <= 128 } || id.Any(char.IsControl)) == true
            || value.SourceOrder?.Any(key => key is not { Length: 64 } || !key.All(char.IsAsciiHexDigit)) == true)
        {
            throw new InvalidDataException("Invalid settings.");
        }
    }
}
