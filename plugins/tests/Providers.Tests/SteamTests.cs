// Exercise Valve's paged JSON contract without a key or network connection.
using Daunloader.Plugins.Steam;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task SteamUsesHeaderAuthenticationAndIncrementalGamePages()
    {
        var token = TestContext.Current.CancellationToken;
        var key = new string('A', 32);
        using var provider = new SteamProvider(new Stub((request, _) =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("api.steampowered.com", uri.Host);
            Assert.Equal("/IStoreService/GetAppList/v1/", uri.AbsolutePath);
            Assert.DoesNotContain(key, uri.AbsoluteUri);
            Assert.Equal(key, Assert.Single(request.Headers.GetValues("X-WebAPI-Key")));
            Assert.Contains("include_games=true", uri.Query);
            if (uri.Query.Contains("max_results=1&", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("if_modified_since", uri.Query);
                return Json("""{"response":{"apps":[{"appid":7,"name":"Orbit"}]}}""");
            }
            Assert.Contains("if_modified_since=900", uri.Query);
            if (uri.Query.Contains("last_appid=42", StringComparison.Ordinal))
                return Json("""{"response":{"apps":[]}}""");
            return Json("""
                {"response":{"apps":[{"appid":0,"name":"Bad"},{"appid":7,"name":"Orbit"},{"appid":9,"name":"  "}],
                  "have_more_results":true,"last_appid":42}}
                """);
        }));
        Assert.NotNull(provider.Validate(new Dictionary<string, string>()));
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.TestAsync(token));
        provider.Configure(new Dictionary<string, string> { ["key"] = key });
        await provider.TestAsync(token);
        var first = await provider.ReadPageAsync(900, 0, token);
        Assert.Equal("Orbit", Assert.Single(first.Entries).Title);
        Assert.Equal(42u, first.Next);
        Assert.Null((await provider.ReadPageAsync(900, 42, token)).Next);
    }

    [Fact]
    public async Task SteamRejectsRepeatedCursors()
    {
        using var provider = new SteamProvider(new Stub((_, _) =>
            Json("""{"response":{"have_more_results":true,"last_appid":42}}""")));
        provider.Configure(new Dictionary<string, string> { ["key"] = new string('a', 32) });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.ReadPageAsync(0, 42, TestContext.Current.CancellationToken));
    }
}
