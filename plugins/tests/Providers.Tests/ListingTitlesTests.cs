using Daunloader.PluginContracts;
using Daunloader.Plugins;
using Daunloader.Plugins.SteamRIP;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task NormalizeTitlesLocallyAndKeepEachMatchingListingInOrder()
    {
        using var source = new SteamRIPSource(new Stub((_, _) => Json("""
            [
              {"link":"https://steamrip.com/one/","title":{"rendered":"One &amp;   Two"},"content":{"rendered":"body"}},
              {"link":"https://other.invalid/","title":{"rendered":"One &amp; Two"}},
              {"link":"https://steamrip.com/different/","title":{"rendered":"Other"}},
              {"link":"https://steamrip.com/two/","title":{"rendered":" ONE &#38; TWO "}}
            ]
            """)));
        var services = new VerificationBroker();
        source.Connect(services);
        var results = await source.SearchAsync("One & Two", TestContext.Current.CancellationToken);
        Assert.Equal(["One & Two", "ONE & TWO"], results.Select(r => r.Title));
        Assert.Equal(["/one/", "/two/"], results.Select(r => r.Target.AbsolutePath));
        Assert.Empty(services.Operations);
    }

    [Fact]
    public void TitleCleanupPreservesLimitsAndDecodesOnce()
    {
        Assert.Equal("One &amp; Two", ListingTitles.Clean("  One &amp;amp;\t Two "));
        Assert.Empty(ListingTitles.Clean("&nbsp;  "));
        Assert.Equal(1024, ListingTitles.Clean(new string('x', 1024)).Length);
        var error = Assert.Throws<PluginFailureException>(() => ListingTitles.Clean(new string('x', 1025)));
        Assert.Equal(PluginFailure.InvalidResponse, error.Reason);
    }
}
