using Daunloader.Examples;
using Daunloader.PluginContracts;

namespace Providers.Tests;

public sealed class DemoTests
{
    [Fact]
    public async Task SettingsChooseAnOfflineDownloadSuggestion()
    {
        var demo = new DemoSource();
        var token = TestContext.Current.CancellationToken;
        var setting = Assert.Single(demo.Settings);
        var defaults = Assert.Single(await demo.SearchAsync("Orbit", token));
        Assert.Equal($"/Orbit-{setting.Default}.zip", defaults.Target.AbsolutePath);

        var values = new Dictionary<string, string> { [setting.Key] = "Linux" };
        Assert.Null(demo.Validate(values));
        demo.Configure(values);
        await demo.TestAsync(token);
        var result = Assert.Single(await demo.SearchAsync("orbit", token));
        Assert.Equal(Assert.Single(demo.Sources).Key, result.SourceKey);
        Assert.Equal(SourceAction.Download, result.Action);
        Assert.Equal("https://example.invalid/Orbit-Linux.zip", result.Target.AbsoluteUri);
        Assert.Empty(await demo.SearchAsync("Unrelated", token));
        values[setting.Key] = "Unknown";
        Assert.NotNull(demo.Validate(values));
        Assert.Throws<ArgumentException>(() => demo.Configure(values));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => demo.SearchAsync("Orbit", new CancellationToken(true)));
    }
}
