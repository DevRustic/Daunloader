// Verifies signed plugin catalogs, package checksums and installation receipts.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

public sealed record PluginRelease(string Id, string Publisher, string Version, int ApiVersion,
    string Source, string Notes, string Sha256, string? Name = null, string? IconPng = null,
    string? Description = null, string? Help = null, string? Changelog = null, PluginAccess? Access = null)
{
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? FriendlyName(Id) : Name;

    public static string FriendlyName(string id)
    {
        var words = id.Split('.')[^1].Replace('-', ' ').Replace('_', ' ');
        return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(words);
    }

    [JsonIgnore]
    public string FileName => $"{Id}-{Version}.zip";
}

/// <summary>Both review and remote packages require a catalog signed by the build-pinned key.</summary>
public sealed partial class SignedChannel
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private readonly string directory;
    private readonly byte[] publicKey;

    private readonly GitHubAppChannel? remote;
    public string Source => remote?.RepositoryName ?? "Daunloader";
    private sealed record Receipt(byte[] Data, byte[] Signature);
    private (Receipt Signed, Uri Assets)? snapshot;

    public SignedChannel(string directory, byte[] publicKey, GitHubAppChannel? github = null)
    {
        this.directory = Path.GetFullPath(directory);
        remote = github;
        this.publicKey = publicKey.ToArray();
    }

    public IReadOnlyList<PluginRelease> Catalog() => Validate(CurrentReceipt());

    internal IReadOnlyList<PluginRelease> Catalog(out int newer) => Validate(CurrentReceipt(), out newer);

    private Receipt CurrentReceipt()
    {
        if (remote != null) return snapshot?.Signed ?? throw new IOException("No verified plugin catalog.");
        var file = Path.Combine(directory, "plugins.json");
        return new(ReadLimited(file, 256 << 10), ReadLimited(file + ".sig", 256));
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (remote == null) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var assets = await remote.LatestAsync("plugins-v", timeout.Token).ConfigureAwait(false)
            ?? throw new IOException("No plugin releases.");
        var data = await remote.ReadAsync(assets, "plugins.json", 256 << 10, timeout.Token).ConfigureAwait(false);
        var signature = await remote.ReadAsync(assets, "plugins.json.sig", 256, timeout.Token).ConfigureAwait(false);
        var receipt = new Receipt(data, signature);
        _ = Validate(receipt);
        snapshot = (receipt, assets);
    }

    public async Task FetchAsync(PluginRelease release, bool approved, CancellationToken cancellationToken)
    {
        if (!approved) throw new UnauthorizedAccessException("Plugin download requires approval.");
        if (remote == null) return;
        if (snapshot is not { } feed || !Validate(feed.Signed).Contains(release))
            throw new InvalidDataException("Review the current catalog again.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var bytes = await remote.ReadAsync(feed.Assets, release.FileName, 16 << 20, timeout.Token).ConfigureAwait(false);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != release.Sha256) throw new InvalidDataException("Plugin integrity check failed.");
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, release.FileName), bytes, timeout.Token).ConfigureAwait(false);
    }

    internal byte[] Proof(PluginRelease release)
    {
        var receipt = CurrentReceipt();
        if (!Validate(receipt).Contains(release)) throw new InvalidDataException("Catalog changed.");
        return JsonSerializer.SerializeToUtf8Bytes(receipt);
    }

    internal PluginRelease VerifyProof(byte[] bytes, string id, string version)
    {
        Receipt? receipt;
        try { receipt = JsonSerializer.Deserialize<Receipt>(bytes); }
        catch (JsonException ex) { throw new InvalidDataException("Unreadable installation receipt.", ex); }
        if (receipt?.Data == null || receipt.Signature == null) throw new InvalidDataException("Incomplete installation receipt.");
        return Validate(receipt).SingleOrDefault(r => r.Id == id && r.Version == version)
            ?? throw new InvalidDataException("Receipt does not match the installed plugin.");
    }

    private PluginRelease[] Validate(Receipt receipt) => Validate(receipt, out _);

    private PluginRelease[] Validate(Receipt receipt, out int newer)
    {
        // Verify the full feed first. Only the ID and API version are stable across future formats.
        var entries = Verify<JsonElement[]>(receipt.Data, receipt.Signature, publicKey);
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        List<PluginRelease> releases = [];
        newer = 0;
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String || !Identifier().IsMatch(id.GetString()!) || !ids.Add(id.GetString()!) ||
                !entry.TryGetProperty("apiVersion", out var api) || api.ValueKind != JsonValueKind.Number ||
                !api.TryGetInt32(out var version) || version < 1)
                throw new InvalidDataException("Invalid or duplicate catalog entry.");
            if (version > PluginApi.Version)
            {
                newer++;
                continue;
            }

            PluginRelease? release;
            try { release = entry.Deserialize<PluginRelease>(Json); }
            catch (JsonException ex) { throw new InvalidDataException("Invalid plugin release.", ex); }
            if (release == null || !PluginApi.Supports(release.ApiVersion) || string.IsNullOrWhiteSpace(release.Publisher) ||
                string.IsNullOrWhiteSpace(release.Source) || release.Name is { Length: > 80 } ||
                release.Name?.Any(char.IsControl) == true)
            {
                throw new InvalidDataException("Incompatible or duplicate catalog entry.");
            }

            if ((release.ApiVersion >= 5) != (release.Access != null)) throw new InvalidDataException("Incompatible permission declaration.");
            CheckAccess(release.Access);
            ValidateRelease(release.Version, release.Notes, release.Sha256);
            releases.Add(release);
        }

        return [.. releases];
    }

    internal static void CheckAccess(PluginAccess? access)
    {
        if (access == null) return;
        if (access.Domains is not { Length: <= 32 } || access.Requires is not { Length: <= 32 }
            || access.Service && (access.Credentials || access.Downloads || access.GameMetadata || access.Domains.Length != 0)
            || access.Domains.Any(host => string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) != UriHostNameType.Dns ||
                !host.Contains('.') || host.EndsWith('.') || !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            throw new InvalidDataException("Invalid plugin permissions.");
        HashSet<string> ids = [];
        foreach (var dependency in access.Requires)
        {
            if (dependency == null || string.IsNullOrEmpty(dependency.Id) || !Identifier().IsMatch(dependency.Id) || !ids.Add(dependency.Id)
                || !Version.TryParse(dependency.Minimum, out var minimum) || minimum.Build < 0 ||
                dependency.Before != null && (!Version.TryParse(dependency.Before, out var limit) || limit <= minimum))
                throw new InvalidDataException("Invalid service dependency.");
        }
    }

    internal byte[] ReadPlugin(PluginRelease release)
    {
        if (!Catalog().Contains(release))
        {
            throw new InvalidDataException("The catalog changed. Review it again.");
        }

        var bytes = ReadLimited(Path.Combine(directory, release.FileName), 16 * 1024 * 1024);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != release.Sha256)
        {
            throw new InvalidDataException("Plugin integrity check failed.");
        }

        return bytes;
    }

    internal static byte[] ReadLimited(string path, int limit)
    {
        using var file = File.OpenRead(path);
        if (file.Length > limit)
        {
            throw new InvalidDataException("File exceeds the allowed size.");
        }

        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private T Read<T>(string name) where T : class
    {
        var path = Path.Combine(directory, name);
        var bytes = ReadLimited(path, 256 * 1024);
        var signature = ReadLimited(path + ".sig", 256);
        return Verify<T>(bytes, signature, publicKey);
    }

    internal static T Verify<T>(byte[] bytes, byte[] signature, byte[] key) where T : class
    {
        try
        {
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(key, out var count);
            if (count != key.Length || !verifier.VerifyData(bytes, signature, HashAlgorithmName.SHA256))
            {
                throw new InvalidDataException("The channel signature is invalid.");
            }

            return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Empty feed.");
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            throw new InvalidDataException("Invalid signed feed.", ex);
        }
    }

    private static void ValidateRelease(string version, string notes, string digest)
    {
        if (!Version.TryParse(version, out var parsed) || parsed.Build < 0 || parsed.ToString(3) != version ||
            string.IsNullOrWhiteSpace(notes) || digest.Length != 64 || !digest.All(char.IsAsciiHexDigitUpper))
        {
            throw new InvalidDataException("Invalid release metadata.");
        }
    }

    [GeneratedRegex(@"\A[a-z][a-z0-9-]*(?:\.[a-z0-9-]+)+\z", RegexOptions.CultureInvariant)]
    internal static partial Regex Identifier();
}
