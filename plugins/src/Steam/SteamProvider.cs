// Reads public game names and App IDs from Valve's paginated store catalog.
using System.Globalization;
using System.Text.Json;
using Daunloader.PluginContracts;

namespace Daunloader.Plugins.Steam;

public sealed class SteamProvider(HttpMessageHandler handler) : IGameIndexProvider, IDisposable
{
    private readonly HttpClient http = new(handler) { Timeout = TimeSpan.FromSeconds(25) };
    private readonly RequestGate requests = new();
    private string key = "";

    public string Id => "org.daunloader.steam";
    public GameIndexInfo Index { get; } = new("steam", "Steam", new Uri("https://store.steampowered.com/app/"));
    public IReadOnlyList<PluginSetting> Settings { get; } =
        [new("key", "Steam Web API key", SettingKind.Secret, Maximum: 32)];

    public string? Validate(IReadOnlyDictionary<string, string> values) =>
        values.TryGetValue("key", out var value) && value is { Length: 32 } && value.All(char.IsAsciiHexDigit)
            ? null : "Enter a 32-character Steam Web API key.";

    public void Configure(IReadOnlyDictionary<string, string> values) =>
        key = Validate(values) == null ? values["key"] : "";

    public async Task TestAsync(CancellationToken cancellationToken)
    {
        var page = await ReadAsync(0, 0, 1, cancellationToken).ConfigureAwait(false);
        if (page.Entries.Length == 0) throw new InvalidDataException();
    }

    public Task<GameIndexPage> ReadPageAsync(long since, uint after, CancellationToken cancellationToken) =>
        ReadAsync(since, after, 10000, cancellationToken);

    private async Task<GameIndexPage> ReadAsync(long since, uint after, int count, CancellationToken token)
    {
        if (key.Length == 0) throw new HttpRequestException("Configure a Steam Web API key.", null, System.Net.HttpStatusCode.Unauthorized);
        var uri = new Uri("https://api.steampowered.com/IStoreService/GetAppList/v1/?" +
            string.Create(CultureInfo.InvariantCulture, $"include_games=true&max_results={count}&last_appid={after}") +
            (since > 0 ? string.Create(CultureInfo.InvariantCulture, $"&if_modified_since={since}") : ""));
        HttpRequestMessage Create()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Add("X-WebAPI-Key", key);
            return request;
        }
        using var response = await requests.SendAsync(http, Create, false, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var result = document.RootElement.GetProperty("response");
        List<GameIndexEntry> entries = [];
        if (result.TryGetProperty("apps", out var apps))
        {
            foreach (var app in apps.EnumerateArray())
            {
                if (!app.TryGetProperty("appid", out var id) || !id.TryGetUInt32(out var number) || number <= after ||
                    !app.TryGetProperty("name", out var name) || name.GetString()?.Trim() is not { Length: > 0 and <= 160 } title ||
                    title.Any(char.IsControl)) continue;
                entries.Add(new(number, title));
            }
        }
        uint? next = result.TryGetProperty("have_more_results", out var more) && more.GetBoolean()
            ? result.GetProperty("last_appid").GetUInt32() : null;
        if (next <= after || (since == 0 && after == 0 && entries.Count == 0)) throw new InvalidDataException();
        return new([.. entries], next);
    }

    public void Dispose()
    {
        key = "";
        http.Dispose();
    }
}
