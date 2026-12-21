using Daunloader.Core;
using Daunloader.PluginContracts;
using Daunloader.Plugins.TPB;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task TpbOnlyOffersExactConfiguredUploadersAndValidDistinctMagnets()
    {
        using var source = new TpbSource(new Stub((request, _) =>
        {
            Assert.Equal("https://apibay.org/q.php?q=Test%20%26%20Title%23&cat=0", request.RequestUri!.AbsoluteUri);
            return Json("""
                [{"id":"21","username":"Uploader","name":"Open & Free #1","info_hash":"1234567890abcdef1234567890abcdef12345678","seeders":"12"},
                 {"id":"22","username":"Uploader2","name":"Impostor","info_hash":"1234567890abcdef1234567890abcdef12345671"},
                 {"id":"23","username":"UPLOADER","name":"Duplicate","info_hash":"1234567890ABCDEF1234567890ABCDEF12345678"},
                 {"id":"24","username":"fixture","name":"Test","info_hash":"1234567890abcdef1234567890abcdef12345679"},
                 {"id":"25","username":"fixture","name":"Invalid","info_hash":"1234567890abcdef1234567890abcdef1234567!"},
                 {"id":"26","username":"fixture","name":"Empty","info_hash":"0000000000000000000000000000000000000000"},
                 {"id":"27","username":"fixture","info_hash":"1234567890abcdef1234567890abcdef12345677"},
                 {"id":"99&redirect=1","username":"fixture","name":"Invalid","info_hash":"1234567890abcdef1234567890abcdef12345675"},
                 {"username":12}, {}, null]
                """);
        }));
        var setting = Assert.Single(source.Settings);
        var values = new Dictionary<string, string> { [setting.Key] = setting.Default };
        Assert.Null(source.Validate(values));
        values[setting.Key] = "Uploader";
        var token = TestContext.Current.CancellationToken;
        source.Configure(values);
        var first = Assert.Single(await source.SearchAsync("Test & Title#", token));
        Assert.Equal(SourceAction.Magnet, first.Action);
        Assert.Equal(Assert.Single(source.Sources).Key, first.SourceKey);
        var listing = Assert.Single(first.Alternatives);
        Assert.Equal(SourceAction.Page, listing.Action);
        Assert.Equal("https://thepiratebay.org/description.php?id=21", listing.Target.AbsoluteUri);
        Assert.Equal("Uploader · 12 seeders", first.Detail);
        Assert.Contains("Open & Free #1", TorrentTarget.Parse(first.Target.OriginalString)!.Label, StringComparison.Ordinal);
        values[setting.Key] = "OtherUser,  Fixture, fixture";
        source.Configure(values);
        Assert.Equal(["TPB: OtherUser", "TPB: Fixture"], source.Sources.Select(s => s.Label));
        Assert.Equal("Test", Assert.Single(await source.SearchAsync("Test & Title#", token)).Title);
        values[setting.Key] = "Fixture, Uploader";
        source.Configure(values);
        Assert.Equal(2, (await source.SearchAsync("Test & Title#", token)).Select(r => r.SourceKey).Distinct().Count());
        foreach (var invalid in new[] { "", "  ", "*", "a,", ",b", "a,,b", "Anonymous", "a\nb" })
        {
            values[setting.Key] = invalid;
            Assert.NotNull(source.Validate(values));
        }
    }
}
