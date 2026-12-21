using System.Text.Json;
using Daunloader.PluginContracts;

namespace Daunloader.Plugins.TPB;

public sealed class TpbSource : IDownloadSource, IDisposable
{
    private const string DefaultUploaders = "dauphong";
    private readonly HttpClient http;
    private Dictionary<string, SourceInfo> allowed = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<SourceInfo> Sources => allowed.Values.ToArray();

    public TpbSource() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }
    public TpbSource(HttpMessageHandler handler) => http = new(handler)
    {
        BaseAddress = new Uri("https://apibay.org/"),
        DefaultRequestHeaders = { UserAgent = { new("Daunloader-TPB", typeof(TpbSource).Assembly.GetName().Version!.ToString(3)) } },
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1 << 20
    };

    public string Id => "org.daunloader.tpb";
    public IReadOnlyList<PluginSetting> Settings { get; } = [
        new("uploaders", "Allowed uploader names (comma-separated)", SettingKind.Text, DefaultUploaders)
    ];

    public string? Validate(IReadOnlyDictionary<string, string> values) =>
        values.TryGetValue("uploaders", out var text) && Settings[0].Accepts(text) &&
        text.Split(',', StringSplitOptions.TrimEntries).All(name => name.Length > 0 &&
            !name.Equals("anonymous", StringComparison.OrdinalIgnoreCase) && !name.Contains('*'))
            ? null : "Enter individual uploader names separated by commas. Anonymous uploads are excluded.";

    public void Configure(IReadOnlyDictionary<string, string> values)
    {
        if (Validate(values) is string error) throw new ArgumentException(error, nameof(values));
        allowed = values["uploaders"].Split(',', StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, name => new SourceInfo(name.ToUpperInvariant(), $"TPB: {name}", Priority: 10),
                StringComparer.OrdinalIgnoreCase);
    }

    public Task TestAsync(CancellationToken cancellationToken) => SearchAsync("DaunloaderConnectionTest", cancellationToken);

    public async Task<IReadOnlyList<SourceResult>> SearchAsync(string title, CancellationToken cancellationToken)
    {
        var data = await http.GetByteArrayAsync(new Uri($"q.php?q={Uri.EscapeDataString(title)}&cat=0", UriKind.Relative),
            cancellationToken).ConfigureAwait(false);
        using var json = JsonDocument.Parse(data);
        var results = new List<SourceResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in json.RootElement.EnumerateArray())
        {
            var uploader = Text(row, "username");
            if (uploader == null || !allowed.TryGetValue(uploader, out var source)) continue;
            var id = Text(row, "id");
            if (id is not { Length: > 0 and <= 20 } || !id.All(char.IsAsciiDigit) || id.All(c => c == '0')) continue;
            var hash = Text(row, "info_hash");
            var name = Text(row, "name");
            if (hash is not { Length: 40 } || !hash.All(char.IsAsciiHexDigit) || hash.All(c => c == '0') ||
                string.IsNullOrWhiteSpace(name) || name.Length > 300 || name.Any(char.IsControl) || !seen.Add(hash)) continue;
            var magnet = new Uri($"magnet:?xt=urn:btih:{hash}&dn={Uri.EscapeDataString(name)}");
            var detail = int.TryParse(Text(row, "seeders"), out var count) && count >= 0
                ? $"{uploader} · {count} {(count == 1 ? "seeder" : "seeders")}" : uploader;
            results.Add(new(name, magnet, SourceAction.Magnet, detail)
            {
                SourceKey = source.Key,
                Alternatives = [new("Open listing", new Uri($"https://thepiratebay.org/description.php?id={id}"), SourceAction.Page)]
            });
        }
        return results;
    }

    private static string? Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    public void Dispose() => http.Dispose();
}
