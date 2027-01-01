using System.Net;
using Daunloader.Plugins.Igdb;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task IgdbMissingCredentialsStayOffline()
    {
        using var provider = new IgdbProvider(new Stub((_, _) => throw new InvalidOperationException("Unexpected request")));
        var values = new Dictionary<string, string> { ["clientId"] = "fixture-client" };
        Assert.NotNull(provider.Validate(values));
        values["secret"] = " ";
        Assert.Throws<ArgumentException>(() => provider.Configure(values));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => provider.TestAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task IgdbOAuthReusesTokenAndShowsOnlyPcShopsWithVerifiedDomains()
    {
        int tokens = 0;
        using var provider = new IgdbProvider(new Stub((request, body) =>
        {
            Assert.DoesNotContain("fixture-secret", request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            if (request.RequestUri.Host == "id.twitch.tv")
            {
                tokens++;
                Assert.Contains("client_secret=fixture-secret", body, StringComparison.Ordinal);
                return Json("""{"access_token":"fixture-token","expires_in":3600}""");
            }
            Assert.Equal("fixture-token", request.Headers.Authorization!.Parameter);
            Assert.Equal("fixture-client", Assert.Single(request.Headers.GetValues("Client-ID")));
            if (body.Contains("search", StringComparison.Ordinal))
            {
                Assert.Contains("external_games.uid", body, StringComparison.Ordinal);
                Assert.EndsWith("; limit 7;", body, StringComparison.Ordinal);
                Assert.Contains("test\\\";", body, StringComparison.Ordinal);
                return Json("""[{"id":12,"name":"Test","external_games":[{"uid":"13","external_game_source":{"name":"Steam"}}]}]""");
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/external_games", StringComparison.Ordinal))
            {
                Assert.Contains("external_game_source.name = \"Steam\" & uid = \"13\"", body, StringComparison.Ordinal);
                return Json("""[{"game":12}]""");
            }
            Assert.Contains("where id = 12;", body, StringComparison.Ordinal);
            Assert.Contains(",url,", body, StringComparison.Ordinal);
            return Json("""
                [{"name":"Test","id":12,"url":"https://www.igdb.com/games/test","total_rating":85.8,"cover":{"image_id":"co12"},"first_release_date":86400,
                "external_games":[{"url":"https://store.steampowered.com/app/invalid/"},
                {"uid":"13","external_game_source":{"name":"Steam"}},
                {"uid":"abc","url":"https://store.epicgames.com/en-US/p/test"},{"uid":"35","external_game_source":{"name":"GOG"}}],
                "websites":[{"url":"https://www.gog.com/en/game/test"},{"url":"https://www.xbox.com/games/test"},
                {"url":"https://www.nintendo.com/game"},{"url":"https://apps.apple.com/example"},
                {"url":"https://store.playstation.com/"},{"url":"https://play.google.com/store"},
                {"url":"https://www.gog.com.evil.invalid/"},{"url":"http://www.gog.com/game"}]}]
                """);
        }));
        provider.Configure(new Dictionary<string, string> { ["clientId"] = "fixture-client", ["secret"] = "fixture-secret" });
        var token = TestContext.Current.CancellationToken;
        var suggestion = Assert.Single(await provider.SearchAsync("test\";", true, token));
        Assert.Equal("Test", suggestion.Title);
        Assert.Equal(12u, suggestion.AppId);
        Assert.Equal("13", Assert.Single(suggestion.Stores!).Identifier);
        var game = await provider.DetailsAsync(13, true, token);
        Assert.NotNull(game);
        Assert.Equal(86, game.PositivePercent);
        Assert.Equal("co12", game.CoverId);
        Assert.Equal("https://www.igdb.com/games/test", game.PageUrl?.AbsoluteUri);
        Assert.Equal("https://images.igdb.com/igdb/image/upload/t_cover_big/co12.jpg", provider.CoverUrl(game.CoverId)?.AbsoluteUri);
        Assert.Null(provider.CoverUrl("../other"));
        Assert.Equal(["Steam", "Epic Games Store", "GOG"], game.Stores!.Select(s => s.Name));
        Assert.Equal("13", game.Stores![0].Identifier);
        Assert.Equal("35", game.Stores[2].Identifier);
        Assert.Equal(1, tokens);
    }

    [Fact]
    public async Task IgdbSearchDetailsAndDashboardShareFourRequestsPerSecond()
    {
        var starts = new List<long>();
        HttpResponseMessage Reply(HttpRequestMessage request, string body)
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Json("""{"access_token":"fixture-token","expires_in":3600}""");
            lock (starts) starts.Add(Environment.TickCount64);
            Assert.Equal("api.igdb.com", request.RequestUri.Host);
            if (request.RequestUri.AbsolutePath == "/v4/popularity_primitives")
                return Json("""[{"game_id":2},{"game_id":1},{"game_id":2}]""");
            if (body.Contains("where id = (2,1)", StringComparison.Ordinal))
                return Json("""[{"id":1,"name":"One"},{"id":2,"name":"Two"}]""");
            if (body.Contains("first_release_date >= 0 & first_release_date < 604800", StringComparison.Ordinal))
                return Json("""[{"id":3,"name":"Three","first_release_date":86400}]""");
            if (body.StartsWith("search \"Fou\";", StringComparison.Ordinal) && body.EndsWith("limit 7;", StringComparison.Ordinal))
                return Json("""[{"id":4,"name":"Four"}]""");
            if (body.StartsWith("search", StringComparison.Ordinal))
            {
                Assert.Contains("genres.name,", body, StringComparison.Ordinal);
                Assert.EndsWith("limit 50;", body, StringComparison.Ordinal);
                return Json("""[{"id":4,"name":"Four","genres":[{"name":"Racing"}]}]""");
            }
            Assert.Contains("where id = 4;", body, StringComparison.Ordinal);
            return Json("""[{"id":4,"name":"Four","url":"https://www.igdb.com.invalid/games/four"}]""");
        }
        using var first = new IgdbProvider(new Stub(Reply));
        using var second = new IgdbProvider(new Stub(Reply));
        var settings = new Dictionary<string, string> { ["clientId"] = "fixture-client", ["secret"] = "fixture-secret" };
        first.Configure(settings);
        second.Configure(settings);
        var token = TestContext.Current.CancellationToken;
        var popular = first.PopularAsync(token);
        var calendar = first.WeekAsync(new DateOnly(1970, 1, 1), token);
        var suggestions = second.SearchAsync("Fou", true, token);
        var search = second.SearchAsync("Four", false, token);
        var details = second.DetailsAsync(4, false, token);
        await Task.WhenAll(popular, calendar, suggestions, search, details);
        Assert.Equal([2u, 1u], (await popular).Select(g => g.AppId));
        Assert.Equal(new DateOnly(1970, 1, 2), Assert.Single(await calendar).ReleaseDate);
        Assert.Equal("Four", Assert.Single(await suggestions).Title);
        Assert.Equal("Racing", Assert.Single(await search).Genre);
        var game = await details;
        Assert.NotNull(game);
        Assert.Null(game.PageUrl);
        Assert.Equal(6, starts.Count);
        for (int i = 4; i < starts.Count; i++) Assert.True(starts[i] - starts[i - 4] >= 1000);
    }
}
