// Finds tagged releases on GitHub and downloads approved app updates.
using System.Text.RegularExpressions;

namespace Daunloader.Infrastructure;

/// <summary>Release assets are untrusted until the signed manifest and the installer digest both verify.</summary>
public sealed partial class GitHubAppChannel : IAppChannel
{
    private readonly HttpClient client;
    private readonly string repository;
    internal string RepositoryName => new Uri(repository).AbsolutePath.TrimStart('/');
    private readonly byte[] key;
    private readonly AppPackage package;

    public GitHubAppChannel(HttpClient client, string repository, byte[] publicKey, AppPackage package = AppPackage.Windows)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(repository);
        if (!Repository().IsMatch(repository) || repository.EndsWith("/.", StringComparison.Ordinal) ||
            repository.EndsWith("/..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Expected a GitHub repository URL.", nameof(repository));
        }

        this.client = client;
        this.package = package;
        key = publicKey.ToArray();
        this.repository = repository;
    }

    public async Task<AppRelease?> CheckAsync(Version current, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var assets = await LatestAsync("app-v", timeout.Token).ConfigureAwait(false);
        if (assets == null) return null;
        var file = package switch
        {
            AppPackage.AppImage => "app-linux-x64-appimage.json",
            AppPackage.Debian => "app-linux-x64-deb.json",
            _ => "app.json"
        };
        var metadata = await ReadAsync(assets, file, 256 * 1024, timeout.Token).ConfigureAwait(false);
        var signature = await ReadAsync(assets, file + ".sig", 256, timeout.Token).ConfigureAwait(false);
        var release = SignedChannel.Verify<AppRelease>(metadata, signature, key);
        if (assets != Assets("app-v" + release.Version)) throw new InvalidDataException("App tag and signed version differ.");
        return SignedChannel.ValidateApp(release, current, package);
    }

    private Uri Assets(string tag) => new(repository + "/releases/download/" + tag + "/");

    internal async Task<Uri?> LatestAsync(string prefix, CancellationToken token)
    {
        for (var page = 1; page <= 10; page++)
        {
            var api = new Uri($"https://api.github.com/repos/{RepositoryName}/releases?per_page=100&page={page}");
            var bytes = await ReadAsync(api, "", 4 << 20, token).ConfigureAwait(false);
            using var json = System.Text.Json.JsonDocument.Parse(bytes);
            Version? latest = null;
            foreach (var item in json.RootElement.EnumerateArray())
            {
                if (item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean()) continue;
                var tag = item.GetProperty("tag_name").GetString();
                if (tag == null || !tag.StartsWith(prefix, StringComparison.Ordinal)
                    || !Version.TryParse(tag.AsSpan(prefix.Length), out var version) || version.Build < 0
                    || tag != prefix + version.ToString(3)) continue;
                if (latest == null || version > latest) latest = version;
            }
            if (latest != null) return Assets(prefix + latest);
            if (json.RootElement.GetArrayLength() < 100) return null;
        }
        throw new IOException("No matching release in the search range.");
    }

    internal async Task<byte[]> ReadAsync(Uri assets, string name, int limit, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, name.Length == 0 ? assets : new Uri(assets, name));
        request.Headers.UserAgent.ParseAdd("Daunloader/1");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(limit, token).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    public async Task<string> StageAsync(AppRelease release, Version current, string destination, bool approved,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!approved)
        {
            throw new UnauthorizedAccessException("Update requires explicit approval.");
        }

        if (release != await CheckAsync(current, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The release changed. Review the update again.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var response = await client.GetAsync(new Uri(Assets("app-v" + release.Version), release.FileName), HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await SignedChannel.StageVerifiedAsync(release, destination, stream, timeout.Token).ConfigureAwait(false);
    }

    [GeneratedRegex(@"\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Repository();
}
