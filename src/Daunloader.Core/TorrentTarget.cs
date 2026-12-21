// Checks magnet links and local torrent paths before handing them to a client.
namespace Daunloader.Core;

/// <summary>A validated BitTorrent magnet or a local .torrent path, with no network or file side effects.</summary>
public sealed class TorrentTarget
{
    private TorrentTarget(string value, bool magnet, string label)
    {
        Value = value;
        IsMagnet = magnet;
        Label = label;
    }

    public string Value { get; }
    public bool IsMagnet { get; }
    public string Label { get; }

    public static bool Recognizes(string? text)
    {
        var input = text?.Trim().Trim('"');
        return input != null && (input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) ||
            (input.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) &&
                (Path.IsPathFullyQualified(input) || input.StartsWith("file:", StringComparison.OrdinalIgnoreCase))));
    }

    public static TorrentTarget? Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var value = input.Trim();
        if (value.Length is 0 or > 16384 || value.Any(char.IsControl))
        {
            return null;
        }

        if (value.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return Magnet(value);
        }

        if (value.StartsWith('"') && value.EndsWith('"') && value.Length > 1)
        {
            value = value[1..^1];
        }

        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile && uri.Host.Length == 0)
        {
            value = uri.LocalPath;
        }

        if (!IsLocalPath(value) || !value.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new TorrentTarget(value, false, Path.GetFileName(value));
    }

    public static bool IsLocalPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
            !path.StartsWith("//", StringComparison.Ordinal) && !path.Any(char.IsControl) &&
            !path.Contains('"') && !path.AsSpan(2).Contains(':');
    }

    private static TorrentTarget? Magnet(string value)
    {
        if (!value.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) ||
            value.Any(char.IsWhiteSpace) || value.IndexOfAny(['"', '\\', '#', '<', '>']) >= 0)
        {
            return null;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && !Uri.IsHexEncoding(value, i))
            {
                return null;
            }
        }

        string? topic = null;
        string? name = null;
        foreach (var parameter in value[8..].Split('&'))
        {
            var parts = parameter.Split('=', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            var item = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
            if (item.Any(char.IsControl))
            {
                return null;
            }

            if (parts[0].Equals("xt", StringComparison.OrdinalIgnoreCase))
            {
                if (!ValidTopic(item))
                {
                    return null;
                }

                topic ??= item;
            }
            else if (parts[0].Equals("dn", StringComparison.OrdinalIgnoreCase) && item.Length is > 0 and <= 180)
            {
                name ??= item;
            }
        }

        return topic == null ? null : new TorrentTarget(value, true, name == null ? topic : $"{name}\n{topic}");
    }

    private static bool ValidTopic(string value)
    {
        if (value.StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase))
        {
            var hash = value[9..];
            return (hash.Length == 40 && hash.All(char.IsAsciiHexDigit)) ||
                (hash.Length == 32 && hash.All(c => char.IsAsciiLetter(c) || c is >= '2' and <= '7'));
        }

        return value.StartsWith("urn:btmh:1220", StringComparison.OrdinalIgnoreCase) &&
            value.Length == 77 && value[13..].All(char.IsAsciiHexDigit);
    }
}
