// Fetch game metadata and share one request schedule across searches, details and the dashboard.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Daunloader.Core;
using Daunloader.PluginContracts;

namespace Daunloader.Plugins.Igdb;

public sealed class IgdbProvider : IGameProvider, IDisposable
{
    private const string Fields = "name,cover.image_id,first_release_date,hypes,total_rating_count";
    private static readonly RequestGate Requests = new();
    private readonly HttpClient http;
    private readonly SemaphoreSlim login = new(1);
    private string client = "", secret = "", access = "";
    private DateTimeOffset expires;

    public IgdbProvider() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }
    public IgdbProvider(HttpMessageHandler handler) => http = new(handler)
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 4 << 20
    };

    public string Id => "org.daunloader.igdb";
    public Uri? CoverUrl(string? coverId) => coverId is { Length: > 0 and < 64 } && coverId.All(char.IsAsciiLetterOrDigit)
        ? new Uri($"https://images.igdb.com/igdb/image/upload/t_cover_big/{coverId}.jpg") : null;

    public IReadOnlyList<PluginSetting> Settings { get; } = [
        new("clientId", "Twitch client ID", SettingKind.Secret),
        new("secret", "Twitch client secret", SettingKind.Secret)
    ];
    public string? Validate(IReadOnlyDictionary<string, string> values) =>
        Settings.All(s => values.TryGetValue(s.Key, out var text) && s.Accepts(text) && !text.Any(char.IsWhiteSpace))
            ? null : "Enter both Twitch credentials without spaces.";
    public void Configure(IReadOnlyDictionary<string, string> values)
    {
        if (Validate(values) is string reason) throw new ArgumentException(reason, nameof(values));
        client = values["clientId"];
        secret = values["secret"];
        expires = default;
    }

    private async Task<string> TokenAsync(CancellationToken token)
    {
        await login.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // API 5 workers report credential errors to the host via HTTP status.
            if (client.Length == 0 || secret.Length == 0)
                throw new HttpRequestException("Configure both Twitch credentials in Plugins.", null, HttpStatusCode.Unauthorized);
            if (expires > DateTimeOffset.UtcNow) return access;
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = client,
                ["client_secret"] = secret,
                ["grant_type"] = "client_credentials"
            });
            using var reply = await http.PostAsync(new Uri("https://id.twitch.tv/oauth2/token"), body, token).ConfigureAwait(false);
            var json = await ParseAsync(reply, token).ConfigureAwait(false);
            access = json.GetProperty("access_token").GetString()!;
            expires = DateTimeOffset.UtcNow.AddSeconds(json.GetProperty("expires_in").GetInt32() - 60);
            return access;
        }
        finally { login.Release(); }
    }

    private static async Task<JsonElement> ParseAsync(HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(bytes);
    }

    private async Task<JsonElement[]> RequestAsync(string resource, string query, CancellationToken token, bool suggestion = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        for (var i = 0; ; i++)
        {
            var bearer = await TokenAsync(timeout.Token).ConfigureAwait(false);
            using var reply = await Requests.SendAsync(http, () =>
            {
                var message = new HttpRequestMessage(HttpMethod.Post, new Uri("https://api.igdb.com/v4/" + resource))
                {
                    Content = new StringContent(query, Encoding.UTF8, "text/plain")
                };
                message.Headers.Add("Client-ID", client);
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                return message;
            }, suggestion, timeout.Token).ConfigureAwait(false);
            if (i == 0 && reply.StatusCode == HttpStatusCode.Unauthorized)
            {
                await login.WaitAsync(timeout.Token).ConfigureAwait(false);
                try { if (access == bearer) expires = default; }
                finally { login.Release(); }
                continue;
            }
            return (await ParseAsync(reply, timeout.Token).ConfigureAwait(false)).EnumerateArray().ToArray();
        }
    }

    public async Task TestAsync(CancellationToken cancellationToken) =>
        _ = await RequestAsync("games", "fields name; limit 1;", cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Game>> SearchAsync(string query, bool suggestions, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Length > 160 || query.Any(char.IsControl)) return [];
        var safe = query.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        const string stores = "external_games.uid,external_games.url,external_games.external_game_source.name";
        var projection = suggestions ? $"fields name,{stores}; limit 7;" : $"fields {Fields},genres.name,{stores}; limit 50;";
        var rows = await RequestAsync("games", $"search \"{safe}\"; {projection}", cancellationToken, suggestions).ConfigureAwait(false);
        return rows.Select(ToGame).ToArray();
    }

    public async Task<Game?> DetailsAsync(uint id, bool steam, CancellationToken cancellationToken)
    {
        if (steam)
        {
            var match = await RequestAsync("external_games", FormattableString.Invariant(
                $"fields game; where external_game_source.name = \"Steam\" & uid = \"{id}\"; limit 1;"), cancellationToken).ConfigureAwait(false);
            if (match.Length == 0) return null;
            id = match[0].GetProperty("game").GetUInt32();
        }
        var query = $"fields {Fields},url,summary,genres.name,platforms.name,total_rating,involved_companies.developer," +
            "involved_companies.company.name,websites.url,external_games.uid,external_games.url,external_games.external_game_source.name; " +
            FormattableString.Invariant($"where id = {id}; limit 1;");
        var games = await RequestAsync("games", query, cancellationToken).ConfigureAwait(false);
        return games.Length == 0 ? null : ToGame(games[0]);
    }

    public async Task<IReadOnlyList<Game>> PopularAsync(CancellationToken cancellationToken)
    {
        var popular = await RequestAsync("popularity_primitives",
            "fields game_id,value; where popularity_type = 2; sort value desc; limit 100;", cancellationToken).ConfigureAwait(false);
        var ids = popular.Select(row => row.GetProperty("game_id").GetUInt32()).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var query = $"fields {Fields}; where id = ({string.Join(',', ids)}); limit 100;";
        var rows = await RequestAsync("games", query, cancellationToken).ConfigureAwait(false);
        return rows.Select(ToGame).OrderBy(g => Array.IndexOf(ids, g.AppId)).ToArray();
    }

    public async Task<IReadOnlyList<Game>> WeekAsync(DateOnly start, CancellationToken cancellationToken)
    {
        var from = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var games = new List<Game>();
        for (var page = 0; page < 10; page++)
        {
            var query = FormattableString.Invariant($"fields {Fields}; where first_release_date >= {from} & first_release_date < {from + 604800}; sort id asc; limit 500; offset {page * 500};");
            var rows = await RequestAsync("games", query, cancellationToken).ConfigureAwait(false);
            games.AddRange(rows.Select(ToGame));
            if (rows.Length < 500) break;
        }
        return games.DistinctBy(g => g.AppId).ToArray();
    }

    private static string Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) ? field.GetString() ?? "" : "";

    private static JsonElement[] Items(JsonElement row, string key) =>
        row.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];

    private static Game ToGame(JsonElement row)
    {
        string Names(string key) => string.Join(", ", Items(row, key).Select(g => Text(g, "name")));
        long Score(string key) => row.TryGetProperty(key, out var count) ? count.GetInt64() : 0;
        var developers = Items(row, "involved_companies").Where(c => c.TryGetProperty("developer", out var d) && d.GetBoolean())
            .Select(c => Text(c.GetProperty("company"), "name"));
        return new(row.GetProperty("id").GetUInt32(), Text(row, "name"), string.Join(", ", developers),
            Names("genres"), Names("platforms"), Text(row, "summary"),
            row.TryGetProperty("first_release_date", out var date) ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(date.GetInt64()).UtcDateTime) : null,
            PositivePercent: row.TryGetProperty("total_rating", out var rating) ? (int)Math.Round(rating.GetDouble()) : null,
            CoverId: row.TryGetProperty("cover", out var cover) ? Text(cover, "image_id") : null,
            Popularity: Score("hypes") + Score("total_rating_count"), Stores: Links(row).DistinctBy(l => l.Name).ToArray())
        {
            PageUrl = Uri.TryCreate(Text(row, "url"), UriKind.Absolute, out var page) &&
                page is { Scheme: "https", Host: "www.igdb.com" or "igdb.com", IsDefaultPort: true, UserInfo.Length: 0 }
                && page.AbsolutePath.StartsWith("/games/", StringComparison.Ordinal) ? page : null
        };
    }

    private static IEnumerable<StoreLink> Links(JsonElement game)
    {
        var external = Items(game, "external_games");
        foreach (var row in external.Concat(Items(game, "websites")))
        {
            var id = Text(row, "uid");
            var source = row.TryGetProperty("external_game_source", out var store) ? Text(store, "name") : "";
            var link = Text(row, "url");
            if (source.Equals("Steam", StringComparison.OrdinalIgnoreCase) && uint.TryParse(id, CultureInfo.InvariantCulture, out var steamId))
                link = $"https://store.steampowered.com/app/{steamId}/";
            if (!Uri.TryCreate(link, UriKind.Absolute, out var url) || url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0) continue;
            var name = url.Host switch
            {
                "store.steampowered.com" when url.AbsolutePath.StartsWith("/app/", StringComparison.Ordinal) => "Steam",
                "store.epicgames.com" => "Epic Games Store",
                "gog.com" or "www.gog.com" => "GOG",
                _ => null
            };
            if (name == null) continue;
            if (name == "Steam")
            {
                id = url.Segments.ElementAtOrDefault(2)?.TrimEnd('/') ?? "";
                if (!uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0) continue;
            }
            if (id.Length == 0)
            {
                var paired = external.FirstOrDefault(item => item.TryGetProperty("external_game_source", out var shop)
                    && string.Equals(Text(shop, "name"), name, StringComparison.OrdinalIgnoreCase));
                id = Text(paired, "uid");
            }
            yield return new(name, url, id.Length == 0 ? null : id);
        }
    }

    public void Dispose()
    {
        http.Dispose();
        login.Dispose();
        access = secret = client = "";
    }
}
