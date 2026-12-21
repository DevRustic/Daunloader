// Exercise the typed file policy and the listing contract used by earlier packages.
using System.Net;
using System.Text.Json;
using Daunloader.PluginContracts;
using Daunloader.Plugins.FitGirl;
using Daunloader.Plugins.SiteVerification;
using Daunloader.Plugins.SteamRIP;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    private sealed class VerificationBroker : IPluginServices, IBrowserAccess
    {
        private readonly SiteVerificationService service = new();
        public VerificationBroker() => service.Connect(this);
        public List<string> Queries { get; } = [];
        public List<string> Operations { get; } = [];
        public List<BrowserRequest> BrowserRequests { get; } = [];
        public bool BrowserSolved { get; set; }
        public string BrowserData { get; set; } = "";
        public bool Available(string id) => id == service.Id;

        public Task<string> CallAsync(string id, string operation, string text, CancellationToken cancellationToken)
        {
            Assert.True(Available(id));
            Queries.Add(text);
            Operations.Add(operation);
            return service.InvokeAsync(operation, text, cancellationToken);
        }

        public Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken)
        {
            BrowserRequests.Add(request);
            return Task.FromResult(new BrowserReply(BrowserSolved, BrowserSolved ? 200 : 403, request.Url,
                "", "fixture-agent", [])
            { Data = BrowserData });
        }
    }

    [Theory]
    [InlineData(403, false)]
    [InlineData(200, false)]
    [InlineData(503, true)]
    public async Task AccessPromptsKeepTheOriginalSearchAndDoNotSharePageData(int status, bool challenge)
    {
        var calls = 0;
        var broker = new VerificationBroker();
        using var source = new SteamRIPSource(new Stub((_, _) =>
        {
            calls++;
            var response = Markup("<a href='https://steamrip.com/other/'>Private title</a>");
            response.StatusCode = (HttpStatusCode)status;
            response.Headers.Add("Set-Cookie", "fixture=value");
            response.Headers.Location = new Uri("https://other.invalid/");
            if (challenge) response.Headers.Add("cf-mitigated", "challenge");
            return response;
        }));
        source.Connect(broker);
        var result = Assert.Single(await source.SearchAsync("Private title", TestContext.Current.CancellationToken));
        Assert.Equal(1, calls);
        Assert.Equal("https://steamrip.com/?s=Private%20title", result.Target.AbsoluteUri);
        Assert.Equal(SourceAction.ImportListing, Assert.Single(result.Alternatives).Action);
        Assert.Equal(["assess", "solve"], broker.Operations);
        using var sent = JsonDocument.Parse(broker.Queries[0]);
        var facts = sent.RootElement;
        Assert.Equal(4, facts.EnumerateObject().Count());
        Assert.Equal(status, facts.GetProperty("Status").GetInt32());
        Assert.Equal(challenge, facts.GetProperty("Challenge").GetBoolean());
        Assert.True(facts.GetProperty("UnexpectedHtml").GetBoolean());
        Assert.False(facts.GetProperty("RetryAfter").GetBoolean());
    }

    [Theory]
    [InlineData(false, 429)]
    [InlineData(true, 429)]
    [InlineData(true, 503)]
    public async Task BusySitesStopWithoutOfferingAnotherRequest(bool missingApi, int status)
    {
        var count = 0;
        using var source = new SteamRIPSource(new Stub((_, _) =>
        {
            if (++count == 1 && missingApi) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(5));
            return response;
        }));
        source.Connect(new VerificationBroker());
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchAsync("Orbit", TestContext.Current.CancellationToken));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(missingApi ? 2 : 1, count);
    }

    [Fact]
    public async Task FitGirlOffersAnOfflineImportOnlyForTheMatchingSiteAndGame()
    {
        var broker = new VerificationBroker();
        using var source = new FitGirlSource(new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden)));
        source.Connect(broker);
        var result = Assert.Single(await source.SearchAsync("Orbit", TestContext.Current.CancellationToken));
        Assert.Equal("https://fitgirl-repacks.site/?s=Orbit", result.Target.AbsoluteUri);
        Assert.Equal(SourceAction.ImportListing, Assert.Single(result.Alternatives).Action);
        const string listing = """
            <link rel="canonical" href="https://fitgirl-repacks.site/orbit/">
            <article><h1>Orbit</h1><a href="https://datanodes.to/example">Filehoster: DataNodes</a></article>
            """;
        var game = source.ReadListing(result.Title, listing);
        Assert.Equal("DataNodes", Assert.Single(game.Alternatives).Label);
        var versioned = listing.Replace("Orbit</h1>", "Orbit – v1.2</h1>", StringComparison.Ordinal);
        Assert.Equal(game.Alternatives, source.ReadListing("Orbit", versioned).Alternatives);
        Assert.Throws<InvalidDataException>(() => source.ReadListing("Orbi", listing));
        Assert.Throws<InvalidDataException>(() => source.ReadListing("Orbit 2", listing));
        Assert.Throws<InvalidDataException>(() => source.ReadListing("Orbit", listing.Replace(".site/", ".site.invalid/", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => source.ReadListing("Orbit", "<h1>Orbit</h1>"));
        Assert.Equal(2, broker.Queries.Count);
    }

    [Fact]
    public async Task SiteVerificationSolvesThroughTheHostBrowser()
    {
        var service = new SiteVerificationService();
        var browser = new RecordingBrowser();
        service.Connect(browser);
        var token = TestContext.Current.CancellationToken;
        var reply = await service.InvokeAsync("solve", """{"url":"https://example.org/path","timeoutSeconds":10}""", token);
        using var result = JsonDocument.Parse(reply);
        Assert.True(result.RootElement.GetProperty("solved").GetBoolean());
        Assert.Equal(200, result.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("https://example.org/path", result.RootElement.GetProperty("url").GetString());
        var request = Assert.Single(browser.Requests);
        Assert.Equal("https://example.org/path", request.Url);
        Assert.Equal(10, request.TimeoutSeconds);
        Assert.Contains("just a moment", request.WaitFor);

        await Assert.ThrowsAsync<PluginFailureException>(() => service.InvokeAsync("solve", "{}", token));
        var offline = new SiteVerificationService();
        var failure = await Assert.ThrowsAsync<PluginFailureException>(() =>
            offline.InvokeAsync("solve", """{"url":"https://example.org/","timeoutSeconds":5}""", token));
        Assert.Equal(PluginFailure.NeedsBrowser, failure.Reason);
        var broken = new SiteVerificationService();
        broken.Connect(new BrokenBrowser());
        failure = await Assert.ThrowsAsync<PluginFailureException>(() =>
            broken.InvokeAsync("solve", """{"url":"https://example.org/","timeoutSeconds":5}""", token));
        Assert.Equal(PluginFailure.NeedsBrowser, failure.Reason);
    }

    private sealed class BrokenBrowser : IBrowserAccess, IPluginServices
    {
        public bool Available(string id) => false;
        public Task<string> CallAsync(string id, string operation, string text, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Browser failed.");
    }

    private sealed class RecordingBrowser : IBrowserAccess, IPluginServices
    {
        public List<BrowserRequest> Requests { get; } = [];
        public bool Available(string id) => false;
        public Task<string> CallAsync(string id, string operation, string text, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new BrowserReply(true, 200, request.Url, "<html></html>", "agent", []));
        }
    }

    [Theory]
    [InlineData(200, false, false, false, "Continue")]
    [InlineData(200, false, true, false, "Browser")]
    [InlineData(200, true, false, false, "Browser")]
    [InlineData(401, false, false, false, "Browser")]
    [InlineData(403, false, false, false, "Browser")]
    [InlineData(404, false, true, false, "Continue")]
    [InlineData(429, true, false, false, "Wait")]
    [InlineData(503, true, false, true, "Wait")]
    [InlineData(503, true, false, false, "Browser")]
    [InlineData(503, false, true, false, "Wait")]
    [InlineData(500, false, true, false, "Continue")]
    public async Task SiteVerificationRetainsListingBehavior(int status, bool challenge, bool unexpectedHtml,
        bool retryAfter, string expected)
    {
        var service = new SiteVerificationService();
        Assert.Empty(service.Settings);
        var text = JsonSerializer.Serialize(new
        {
            Status = status,
            Challenge = challenge,
            UnexpectedHtml = unexpectedHtml,
            RetryAfter = retryAfter
        });
        Assert.Equal(expected, await service.InvokeAsync("assess", text, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FileVerificationRequiresAnExplicitSignalEvenWhenHtmlOrAccessIsUnexpected()
    {
        var service = new SiteVerificationService();
        var token = TestContext.Current.CancellationToken;
        foreach (var status in new[] { 200, 401, 403 })
        {
            var refusal = JsonSerializer.Serialize(new { Status = status, UnexpectedHtml = true });
            var check = JsonSerializer.Serialize(new { Status = status, Challenge = true });
            Assert.Equal("Continue", await service.InvokeAsync("assess-file", refusal, token));
            Assert.Equal("Browser", await service.InvokeAsync("assess-file", check, token));
        }
        Assert.Equal("Wait", await service.InvokeAsync("assess-file", """{"Status":429}""", token));
    }

    [Theory]
    [InlineData(200, false, null, "Continue", null)]
    [InlineData(302, false, null, "Continue", null)]
    [InlineData(200, true, null, "Verify", null)]
    [InlineData(401, false, null, "Blocked", null)]
    [InlineData(403, false, 3, "Blocked", null)]
    [InlineData(403, true, 3, "Verify", null)]
    [InlineData(404, false, null, "Blocked", null)]
    [InlineData(429, false, 10, "Retry", 10)]
    [InlineData(503, false, null, "Retry", null)]
    [InlineData(503, true, 2, "Verify", null)]
    public async Task FileAssessmentIdentifiesTheActionAndDelay(int status, bool challenge, int? retryAfterSeconds,
        string expectedAction, int? expectedDelay)
    {
        var service = new SiteVerificationService();
        var request = JsonSerializer.Serialize(new { status, challenge, retryAfterSeconds });
        var reply = await service.InvokeAsync("classify-file", request, TestContext.Current.CancellationToken);
        using var result = JsonDocument.Parse(reply);
        Assert.Equal(expectedAction, result.RootElement.GetProperty("action").GetString());
        Assert.Equal(expectedDelay, result.RootElement.GetProperty("retryAfterSeconds").Deserialize<int?>());
    }

    [Fact]
    public async Task SiteVerificationRejectsInvalidAndCancelledCalls()
    {
        var service = new SiteVerificationService();
        var token = TestContext.Current.CancellationToken;
        var unknown = await Assert.ThrowsAsync<PluginFailureException>(() => service.InvokeAsync("open", "{}", token));
        Assert.Equal(PluginFailure.NotFound, unknown.Reason);
        foreach (var invalid in new[] { "{}", """{"status":403,"challenge":false,"retryAfterSeconds":-1}""" })
        {
            var failure = await Assert.ThrowsAsync<PluginFailureException>(() => service.InvokeAsync("classify-file", invalid, token));
            Assert.Equal(PluginFailure.InvalidResponse, failure.Reason);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InvokeAsync("assess", "{}", token));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InvokeAsync("assess", new string(' ', 257), token));
        await Assert.ThrowsAsync<JsonException>(() => service.InvokeAsync("assess", "{", token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.InvokeAsync("assess", "{}", new CancellationToken(true)));
    }
}
