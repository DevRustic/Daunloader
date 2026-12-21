// Check how mirror requests handle public pages, throttling and denied access.
using System.Net;
using System.Text.Json;
using Daunloader.PluginContracts;
using Daunloader.Plugins.FitGirl;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    [Theory]
    [InlineData("<a aria-label='Download file' href='/file/a'><svg></svg></a>")]
    [InlineData("<button title='Download' data-download-url='/file/a'></button>")]
    [InlineData("<button data-download-url='/file/a'><svg></svg></button>")]
    [InlineData("<a href='/file/a'><span><button>Download file</button></span></a>")]
    [InlineData("<form action='/file/a'><button>Download</button></form>")]
    [InlineData("<form method='get'><input type='submit' value='Download' formaction='/file/a'></form>")]
    public async Task PlainDownloadButtonsResolveFromOnePublicResponse(string html)
    {
        var requests = 0;
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            requests++;
            return Markup(html);
        }));
        var file = await source.ResolveAsync(new Uri("https://fuckingfast.co/offline"), TestContext.Current.CancellationToken);
        Assert.Equal("https://fuckingfast.co/file/a", file.AbsoluteUri);
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("<button data-download-url='/file/a' disabled>Download</button>")]
    [InlineData("<a class='disabled' href='/file/a'>Download</a>")]
    [InlineData("<a href='/file/a' aria-disabled='true'>Download</a>")]
    [InlineData("<a href='https://elsewhere.invalid/file'>Download</a>")]
    [InlineData("<form method='post' action='/file/a'><button>Download</button></form>")]
    [InlineData("<form action='/file/a'><input type='hidden' name='value'><button>Download</button></form>")]
    [InlineData("<form action='/file/a'><iframe></iframe><button>Download</button></form>")]
    [InlineData("<a href='#instructions'>Download guide</a>")]
    public async Task PlainDownloadButtonsRejectInactiveOrUnrelatedTargets(string html)
    {
        using var source = new FitGirlSource(new Stub((_, _) => Markup(html)));
        var error = await Assert.ThrowsAsync<PluginFailureException>(() => source.ResolveAsync(
            new Uri("https://fuckingfast.co/offline"), TestContext.Current.CancellationToken));
        Assert.Equal(PluginFailure.NoFile, error.Reason);
    }

    [Theory]
    [InlineData("fuckingfast.co")]
    [InlineData("datanodes.to")]
    public async Task FileHostCanRequireAnIdentifiedClientAndHtml(string host)
    {
        var count = 0;
        using var source = new FitGirlSource(new Stub((request, _) =>
        {
            count++;
            Assert.Equal(host, request.RequestUri!.Host);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            if (!request.Headers.UserAgent.Any(item => item.Product?.Name == "Daunloader-FitGirl") ||
                !request.Headers.Accept.Any(item => item.MediaType == "text/html"))
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            return Markup("<a href='/download/demo.zip' download>Download</a>");
        }));
        var broker = new VerificationBroker();
        source.Connect(broker);
        var file = await source.ResolveAsync(new Uri($"https://{host}/offline"), TestContext.Current.CancellationToken);
        Assert.Equal("/download/demo.zip", file.AbsolutePath);
        Assert.Equal(1, count);
        Assert.Empty(broker.Queries);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task FileHostRefusalBecomesBrowserPromptWhenVerificationAvailable(int status)
    {
        var count = 0;
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            count++;
            var response = Markup("<a href='/wrong.zip' download>Download</a>");
            response.StatusCode = (HttpStatusCode)status;
            return response;
        }));
        var broker = new VerificationBroker();
        source.Connect(broker);
        var error = await Assert.ThrowsAsync<PluginFailureException>(() => source.ResolveAsync(
            new Uri("https://datanodes.to/offline"), TestContext.Current.CancellationToken));
        Assert.Equal(PluginFailure.NeedsBrowser, error.Reason);
        Assert.Equal(["assess", "solve"], broker.Operations);
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(403)]
    public async Task FileHostChallengeStopsBeforeParsingOrRetrying(int status)
    {
        var count = 0;
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            count++;
            var response = Markup("<a href='/wrong.zip' download>Download</a>");
            response.StatusCode = (HttpStatusCode)status;
            response.Headers.Add("cf-mitigated", "challenge");
            response.Headers.Add("Set-Cookie", "fixture=value");
            return response;
        }));
        var broker = new VerificationBroker();
        source.Connect(broker);
        var error = await Assert.ThrowsAsync<PluginFailureException>(() => source.ResolveAsync(
            new Uri("https://fuckingfast.co/offline"), TestContext.Current.CancellationToken));
        Assert.Equal(PluginFailure.NeedsBrowser, error.Reason);
        Assert.Equal(1, count);
        Assert.Equal(["assess", "solve"], broker.Operations);
        Assert.Single(broker.BrowserRequests);
        using var sent = JsonDocument.Parse(broker.Queries[0]);
        var facts = sent.RootElement;
        Assert.Equal(4, facts.EnumerateObject().Count());
        Assert.Equal(status, facts.GetProperty("Status").GetInt32());
        Assert.True(facts.GetProperty("Challenge").GetBoolean());
        Assert.False(facts.GetProperty("UnexpectedHtml").GetBoolean());
        Assert.False(facts.GetProperty("RetryAfter").GetBoolean());
    }

    [Fact]
    public async Task FileHostChallengeIsSolvedAndDownloadActionRunsInTheBrowser()
    {
        var count = 0;
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            count++;
            var challenge = Markup("<title>Just a moment...</title>");
            challenge.StatusCode = HttpStatusCode.Forbidden;
            challenge.Headers.Add("cf-mitigated", "challenge");
            return challenge;
        }));
        var broker = new VerificationBroker { BrowserSolved = true, BrowserData = "https://dl.fuckingfast.co/dl/fixture" };
        source.Connect(broker);
        var file = await source.ResolveAsync(new Uri("https://fuckingfast.co/offline"), TestContext.Current.CancellationToken);
        Assert.Equal("https://dl.fuckingfast.co/dl/fixture", file.AbsoluteUri);
        Assert.Equal(1, count);
        var request = Assert.Single(broker.BrowserRequests);
        Assert.Equal("https://fuckingfast.co/offline", request.Url);
        Assert.Contains("\"/f/offline/go\"", request.Script);
        Assert.Null(request.Referer);
        Assert.Contains("solve", broker.Operations);
    }

    [Fact]
    public async Task DataNodesInteractiveFlowRunsInTheBrowserAndKeepsTheDownloadTarget()
    {
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://datanodes.to/download");
            return redirect;
        }));
        var broker = new VerificationBroker
        {
            BrowserSolved = true,
            BrowserData = "https://tunnel5.dlproxy.uk/download/fixture"
        };
        source.Connect(broker);
        var file = await source.ResolveAsync(new Uri("https://datanodes.to/offline/file.rar"),
            TestContext.Current.CancellationToken);
        Assert.Equal("https://tunnel5.dlproxy.uk/download/fixture", file.AbsoluteUri);
        var request = Assert.Single(broker.BrowserRequests);
        Assert.Equal(30, request.TimeoutSeconds);
        Assert.Contains("data-dl-free", request.Script);
        Assert.Contains("method_free", request.Script);
        Assert.Contains("'__next__'", request.Script);
        Assert.Contains("solve", broker.Operations);
    }

    [Fact]
    public async Task FileHostChallengeReturnsTheSolvedPageToTheSource()
    {
        var count = 0;
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            count++;
            var challenge = Markup("<title>Just a moment...</title>");
            challenge.StatusCode = HttpStatusCode.Forbidden;
            challenge.Headers.Add("cf-mitigated", "challenge");
            return challenge;
        }));
        var broker = new VerificationBroker();
        source.Connect(broker);
        var error = await Assert.ThrowsAsync<PluginFailureException>(() => source.ResolveAsync(
            new Uri("https://fuckingfast.co/offline"), TestContext.Current.CancellationToken));
        Assert.Equal(PluginFailure.NeedsBrowser, error.Reason);
        Assert.Equal(1, count);
        Assert.Equal(["assess", "solve"], broker.Operations);
        Assert.Single(broker.BrowserRequests);
    }

    [Fact]
    public async Task FileHostCooldownAppliesToOtherPartsButNotAnotherMirror()
    {
        var count = 0;
        using var source = new FitGirlSource(new Stub((request, _) =>
        {
            count++;
            if (request.RequestUri!.Host == "datanodes.to") return Markup("<a href='/download/demo.zip' download>Download</a>");
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(1));
            return response;
        }));
        source.Connect(new VerificationBroker());
        var token = TestContext.Current.CancellationToken;
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => source.ResolveAsync(new Uri("https://fuckingfast.co/part1"), token));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        var paused = await Assert.ThrowsAsync<PluginFailureException>(() => source.ResolveAsync(new Uri("https://fuckingfast.co/part2"), token));
        Assert.Equal(PluginFailure.RateLimited, paused.Reason);
        Assert.Equal("/download/demo.zip", (await source.ResolveAsync(new Uri("https://datanodes.to/offline"), token)).AbsolutePath);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task FileHostResumesAfterAShortExplicitWait()
    {
        var count = 0;
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            if (++count > 1) return Markup("<a href='/download/demo.zip' download>Download</a>");
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
            return response;
        }));
        source.Connect(new VerificationBroker());
        var file = await source.ResolveAsync(new Uri("https://datanodes.to/offline"), TestContext.Current.CancellationToken);
        Assert.Equal("/download/demo.zip", file.AbsolutePath);
        Assert.Equal(2, count);
    }
}
