using Daunloader.PluginContracts;

namespace Daunloader.Examples;

public sealed class DemoSource : IDownloadSource
{
    private static readonly PluginSetting Platform = new("platform", "Platform", SettingKind.Choice,
        "Windows", Choices: ["Windows", "Linux"]);
    private string platform = Platform.Default;

    public string Id => "org.daunloader.demo";
    public IReadOnlyList<PluginSetting> Settings => [Platform];
    public IReadOnlyList<SourceInfo> Sources => [new("demo", "Offline demo")];

    public string? Validate(IReadOnlyDictionary<string, string> values) =>
        values.TryGetValue(Platform.Key, out var value) && Platform.Accepts(value) ? null : "Choose Windows or Linux.";

    public void Configure(IReadOnlyDictionary<string, string> values)
    {
        if (Validate(values) is { } error) throw new ArgumentException(error, nameof(values));
        platform = values[Platform.Key];
    }

    public Task TestAsync(CancellationToken cancellationToken) => SearchAsync("Orbit", cancellationToken);

    public Task<IReadOnlyList<SourceResult>> SearchAsync(string title, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(title, "Orbit", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<IReadOnlyList<SourceResult>>([]);

        // The host reviews the suggestion. This example has no real file or network client.
        var file = new Uri($"https://example.invalid/Orbit-{platform}.zip");
        return Task.FromResult<IReadOnlyList<SourceResult>>(
            [new($"Orbit demo for {platform}", file, SourceAction.Download) { SourceKey = "demo" }]);
    }
}
