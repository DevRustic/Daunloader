using System.Net;
using Daunloader.Core;
using Daunloader.PluginContracts;
using Daunloader.Plugins.FitGirl;
using Daunloader.Plugins.SteamRIP;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task SiteSearchAcceptsOnlyPagesFromItsOwnSite()
    {
        using var source = new FitGirlSource(new Stub((request, _) =>
        {
            Assert.Equal("https://fitgirl-repacks.site/wp-json/wp/v2/posts", request.RequestUri!.GetLeftPart(UriPartial.Path));
            Assert.Contains("search=A%20%26%20B", request.RequestUri.AbsoluteUri, StringComparison.Ordinal);
            return Json("""
                [{"title":{"rendered":"A &amp; B"},"link":"https://fitgirl-repacks.site/fixture/"},
                 {"title":{"rendered":"Other"},"link":"https://fitgirl-repacks.site.invalid/fixture/"},
                 {"title":{"rendered":"Unsafe"},"link":"http://fitgirl-repacks.site/fixture/"},
                 {"title":{"rendered":"User"},"link":"https://user@fitgirl-repacks.site/fixture/"},
                 {"title":{"rendered":"Port"},"link":"https://fitgirl-repacks.site:8888/fixture/"}, {"title":1}, null]
                """);
        }));
        var result = Assert.Single(await source.SearchAsync("A & B", TestContext.Current.CancellationToken));
        Assert.Equal("A & B", result.Title);
        Assert.Equal(SourceAction.Page, result.Action);
        Assert.Equal("https://fitgirl-repacks.site/fixture/", result.Target.AbsoluteUri);
        Assert.Empty(result.Alternatives);
    }

    private static HttpResponseMessage Post(string site, string html) => Json(System.Text.Json.JsonSerializer.Serialize(new[]
    {
        new { title = new { rendered = "Orbit Breaker" }, link = $"https://{site}/orbit/", content = new { rendered = html } }
    }));

    [Fact]
    public async Task FitGirlKeepsHostPriorityUsesWholeListsAndPairsOnlyThe1337xMagnet()
    {
        var requests = 0;
        using var source = new FitGirlSource(new Stub((request, _) =>
        {
            requests++;
            Assert.Equal("fitgirl-repacks.site", request.RequestUri!.Host);
            return Post("fitgirl-repacks.site", """
                <ul>
                <li><a href="https://paste.fitgirl-repacks.site/data">Filehoster: DataNodes</a>
                    <a href="https://datanodes.to/a">part01.rar</a></li>
                <li><a href="https://fuckingfast.co/a">part01.rar</a>
                    <a href="https://paste.fitgirl-repacks.site/full?a=1&amp;b=2"><b>Filehoster: FuckingFast</b></a></li>
                <li><a href="https://other.invalid/">Other</a> [<a href="magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567">magnet</a>]</li>
                <li><a href="https://1337x.to/torrent/42/">1337x</a> | [<a href="magnet:?xt=urn:btih:1234567890abcdef1234567890abcdef12345678&amp;dn=Orbit">magnet</a>]</li>
                </ul>
                """);
        }));
        Assert.Single(source.Sources);
        Assert.Equal(0, requests);
        var result = Assert.Single(await source.SearchAsync("Orbit Breaker", TestContext.Current.CancellationToken));
        Assert.Equal(1, requests);
        Assert.Equal(["FuckingFast", "Magnet", "DataNodes"], result.Alternatives.Select(o => o.Label));
        Assert.Equal([SourceAction.Files, SourceAction.Magnet, SourceAction.Files], result.Alternatives.Select(o => o.Action));
        Assert.Equal("https://paste.fitgirl-repacks.site/full?a=1&b=2", result.Alternatives[0].Target.GetLeftPart(UriPartial.Query));
        Assert.EndsWith("&dn=Orbit", result.Alternatives[1].Target.OriginalString, StringComparison.Ordinal);
        Assert.Equal("https://paste.fitgirl-repacks.site/data", result.Alternatives[2].Target.GetLeftPart(UriPartial.Query));
    }

    [Fact]
    public async Task FitGirlFindsThePreferredMagnetAcrossInterveningLinksInTheSameRow()
    {
        using var source = new FitGirlSource(new Stub((_, _) => Post("fitgirl-repacks.site", """
            <h3>Download Mirrors (Torrent)</h3>
            <ul>
              <li><a href="https://rutor.info/torrent/7/">RuTor</a>
                  <a href="magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567">magnet</a></li>
              <li><a href="https://1337x.to/torrent/42/">1337x</a> / <a href="https://example.invalid/kat">KAT</a>
                  <a href="magnet:?xt=broken">invalid</a>
                  <span><a href="magnet:?xt=urn:btih:1234567890abcdef1234567890abcdef12345678&amp;dn=Orbit">magnet</a></span>
                  <a href="https://example.invalid/only.torrent">torrent file only</a></li>
            </ul>
            """)));
        var result = Assert.Single(await source.SearchAsync("Orbit", TestContext.Current.CancellationToken));
        var option = Assert.Single(result.Alternatives);
        Assert.Equal(SourceAction.Magnet, option.Action);
        Assert.EndsWith("&dn=Orbit", option.Target.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FitGirlCanUseAnotherListedTorrentMirrorWhenThePreferredOneHasNoMagnet()
    {
        using var source = new FitGirlSource(new Stub((_, _) => Post("fitgirl-repacks.site", """
            <h3>Download Mirrors (Torrent)</h3>
            <ul>
              <li><a href="https://1337x.to/torrent/1/">1337x</a></li>
              <li><a href="https://rutor.info/torrent/7/">RuTor</a>
                  <a href="magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567">magnet</a></li>
            </ul>
            """)));
        var result = Assert.Single(await source.SearchAsync("Orbit", TestContext.Current.CancellationToken));
        Assert.Equal(SourceAction.Magnet, Assert.Single(result.Alternatives).Action);
    }

    [Fact]
    public async Task FitGirlSkipsUnpairedAndInvalidMagnetsAndMisleadingHosts()
    {
        using var source = new FitGirlSource(new Stub((_, _) => Post("fitgirl-repacks.site", """
            <a href="https://datanodes.to/orbit">Filehoster: DataNodes</a>
            <a href="https://fuckingfast.co.invalid/fake">Filehoster: FuckingFast</a>
            <a href="https://paste.fitgirl-repacks.site@other.invalid/x">Filehoster: FuckingFast</a>
            <a href="https://fuckingfast.co/file">part01.rar</a>
            <li><a href="https://1337x.to/torrent/1/">1337x</a> [<a href="magnet:?xt=invalid">magnet</a>]</li>
            <li><a href="https://1337x.to/torrent/2/">1337x</a><ul>
             <li><a href="magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567">magnet</a></li></ul></li>
            <li><a href="magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567">magnet</a></li>
            <li><a href="https://1337x.to.invalid/">1337x</a> [<a href="magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567">magnet</a>]</li>
            """)));
        var result = Assert.Single(await source.SearchAsync("Orbit", TestContext.Current.CancellationToken));
        Assert.Equal("DataNodes", Assert.Single(result.Alternatives).Label);
    }

    [Fact]
    public async Task SteamRipKeepsListingOrderAndDropsInvalidDuplicateAndUnrelatedLinks()
    {
        using var source = new SteamRIPSource(new Stub((_, _) => Post("steamrip.com", """
            <p><a href="https://example.invalid/home">Publisher</a></p>
            <h3>Download Links</h3>
            <p><a href="https://gofile.io/d/fixture"><span>GoFile</span></a></p>
            <a href="https://gofile.io/d/fixture">Repeat</a>
            <a href="http://example.invalid/unsafe">Unsafe</a><a href="javascript:alert()">Other</a>
            <a href="https://user@example.invalid/">Credentials</a><a href="https://localhost/file">Local</a>
            <a href="https://steamrip.com/help">Help</a>
            <a href="https://mirror.example.org/abc">Mirror</a>
            <a href="https://buzzheavier.com/fixture">Buzzheavier</a>
            <h3>System Requirements</h3><a href="https://example.invalid/specs">Specs</a>
            """)));
        var result = Assert.Single(await source.SearchAsync("Orbit Breaker", TestContext.Current.CancellationToken));
        Assert.Equal(["gofile.io", "mirror.example.org", "buzzheavier.com"], result.Alternatives.Select(o => o.Target.Host));
        Assert.All(result.Alternatives, option => Assert.Equal(SourceAction.Files, option.Action));
        Assert.Equal("GoFile", result.Alternatives[0].Label);
    }

    [Fact]
    public async Task SteamRipRecognizesStandaloneMirrorsAndUsesTheActualHostForGenericOrIncorrectLabels()
    {
        using var source = new SteamRIPSource(new Stub((_, _) => Post("steamrip.com", """
            <div class="download-links"><a href="https://example.org/game">GoFile</a></div>
            <a class="su-button" href="https://mirror.example.com/demo">Download</a>
            <h3>How to download</h3><a href="https://example.org/guide">Read the guide</a>
            <div class="wp-block-button"><a href="https://gofile.io/d/demo">GoFile</a></div>
            """)));
        var result = Assert.Single(await source.SearchAsync("Orbit Breaker", TestContext.Current.CancellationToken));
        Assert.Equal(["example.org", "mirror.example.com", "GoFile"], result.Alternatives.Select(o => o.Label));
    }

    [Fact]
    public async Task SteamRipFollowsOnlyTheMatchingPublicListingWhenTheJsonRouteIsMissing()
    {
        var calls = 0;
        using var source = new SteamRIPSource(new Stub((request, _) =>
        {
            calls++;
            var url = request.RequestUri!;
            Assert.Equal("steamrip.com", url.Host);
            if (url.AbsolutePath.StartsWith("/wp-json/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.Query.StartsWith("?s=", StringComparison.Ordinal)) return Markup("""
                <a href="https://example.invalid/ad/">Orbit Breaker</a>
                <a href="https://steamrip.com/other/">Orbit Breaker 2 Free Download</a>
                <a href="https://steamrip.com/listing/">Orbit Breaker Free Download</a>
                """);
            Assert.Equal("/listing/", url.AbsolutePath);
            return Markup("""
                <link rel="canonical" href="https://steamrip.com/listing/"><h1>Orbit Breaker Free Download</h1>
                <div class="entry-content"><a href="https://bzzhr.to/synthetic">Download Here</a></div>
                """);
        }));
        var listing = Assert.Single(await source.SearchAsync("Orbit Breaker", TestContext.Current.CancellationToken));
        Assert.Equal("BZZHR", Assert.Single(listing.Alternatives).Label);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task AChallengeOffersTheOriginalSearchInTheBrowserWithoutFollowingAnyLinks()
    {
        using var source = new SteamRIPSource(new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden)));
        var result = Assert.Single(await source.SearchAsync("A & B?", TestContext.Current.CancellationToken));
        Assert.Equal(SourceAction.Page, result.Action);
        Assert.Equal("https://steamrip.com/?s=A%20%26%20B%3F", result.Target.AbsoluteUri);
        Assert.Equal(SourceAction.ImportListing, Assert.Single(result.Alternatives).Action);
    }

    private static HttpResponseMessage Markup(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "text/html")
    };

    [Theory]
    [InlineData("fuckingfast.co", "#")]
    [InlineData("datanodes.to", "/")]
    public async Task ComponentMarkersSurvivePrefixesMixedSeparatorsAndSplitArchives(string host, string separator)
    {
        using var source = new FitGirlSource(new Stub((_, _) => throw new InvalidOperationException("Unexpected request")));
        var names = new[]
        {
            "setup-fitgirl-selective-eng-rus-pol-cze.bin.part1.rar",
            "setup-fitgirl-selective-eng-rus-pol-cze.bin.part2.rar",
            "Pack_v2.FIT_GIRL.Optional.Bonus.7z.001",
            "Pack_v2.fit_girl.optional.bonus.7z.002",
            "Title - FG_selective_voice.bin",
            "setup-fitgirl-selective-japanese.bin",
            "optionalized-game.part1.rar", "notfg-selective-base.bin", "main-fitgirl-repacks.site.part1.rar"
        };
        var links = string.Join("\n", names.Select((name, i) => $"https://{host}/sample{i}{separator}{Uri.EscapeDataString(name)}"));
        var files = await source.ReadFileListAsync(new(new Uri("https://paste.fitgirl-repacks.site/demo"), host, links),
            TestContext.Current.CancellationToken);
        Assert.Equal(names.Skip(6), files.Where(f => f.OptionalGroup == null).Select(f => f.Name));
        Assert.Equal(names.Take(6), files.Where(f => f.OptionalGroup != null).Select(f => f.Name));
        Assert.Equal([2, 2, 1, 1], files.Skip(3).GroupBy(f => f.OptionalGroup).Select(g => g.Count()));
    }

    [Theory]
    [InlineData("fuckingfast.co")]
    [InlineData("datanodes.to")]
    public async Task MirrorListsOnlyDiscoverFilesUntilTheQueueRequestsOne(string host)
    {
        var calls = 0;
        var separator = host == "fuckingfast.co" ? "#" : "/";
        using var source = new FitGirlSource(new Stub((request, _) =>
        {
            calls++;
            var url = request.RequestUri!;
            if (url.Host == "paste.fitgirl-repacks.site") return Markup($"""
                <pre>https://{host}/demo-a{separator}sample.part01.rar
                https://{host}/demo-b{separator}sample.part02.rar
                https://{host}/demo-c{separator}fg-selective-test-vo.bin
                https://{host}/demo-d{separator}fg-optional-test.part1.rar
                https://{host}/demo-e{separator}fg-optional-test.part2.rar</pre>
                <a href="https://{host}/demo-a{separator}sample.part01.rar">Repeat</a>
                <script>https://{host}/script{separator}ignored.rar</script>
                <a href="https://unrelated.invalid/file">Unrelated</a>
                """);
            Assert.Equal(host, url.Host);
            Assert.Empty(url.Fragment);
            return host == "fuckingfast.co"
                ? Markup("""<script>window.open("https://cdn.fuckingfast.co/dl/fixture")</script>""")
                : Markup("""<a href="/fixture.zip" download>Download File</a>""");
        }));
        var token = TestContext.Current.CancellationToken;
        var files = await source.ReadFileListAsync(new(new Uri("https://paste.fitgirl-repacks.site/demo"), host), token);
        Assert.Equal(1, calls);
        Assert.Equal(5, files.Count);
        Assert.Equal("sample.part01.rar", files[0].Name);
        Assert.Null(files[0].OptionalGroup);
        Assert.Equal("fg-selective-test-vo", files[2].OptionalGroup);
        Assert.Equal("fg-optional-test", files[3].OptionalGroup);
        Assert.Equal(files[3].OptionalGroup, files[4].OptionalGroup);
        var direct = await source.ResolveAsync(files[1].Page, token);
        Assert.Equal(2, calls);
        Assert.EndsWith(host, direct.Host, StringComparison.Ordinal);
        Assert.NotEqual(files[1].Page, direct);
    }

    [Fact]
    public async Task MirrorChoicesPreserveTheSameSharedPageAndOnlyReadTheSelectedHost()
    {
        const string url = "https://paste.fitgirl-repacks.site/?0000000000000000#synthetic";
        var calls = 0;
        using var source = new FitGirlSource(new Stub((_, _) =>
        {
            calls++;
            return Post("fitgirl-repacks.site", $"""
                <a href="{url}">Filehoster: FuckingFast</a>
                <a href="{url}">Filehoster: DataNodes</a>
                """);
        }));
        var token = TestContext.Current.CancellationToken;
        var menu = Assert.Single(await source.SearchAsync("Orbit", token));
        Assert.Equal(["fuckingfast.co", "datanodes.to"], menu.Alternatives.Select(m => m.FileHost));
        const string links = """
            ##Download links
            - https://fuckingfast.co/synthetic#archive.part01.rar
            - https://datanodes.to/synthetic/archive.part01.rar
            - https://fuckingfast.co/extra#fg-optional-extra.bin
            - https://datanodes.to/extra/fg-optional-extra.bin
            - https://other.invalid/synthetic/ignored.zip
            """;
        foreach (var option in menu.Alternatives)
        {
            Assert.Equal(url, option.Target.AbsoluteUri);
            var files = await source.ReadFileListAsync(new(option.Target, option.FileHost!, links), token);
            Assert.Equal(["archive.part01.rar", "fg-optional-extra.bin"], files.Select(f => f.Name));
            Assert.All(files, f => Assert.Equal(option.FileHost, f.Page.Host));
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConfirmationLinksStayInTheBrowserAndWrongHostListsAreRejected()
    {
        using var source = new FitGirlSource(new Stub((_, _) => throw new InvalidOperationException("Unexpected request")));
        var request = new FileListRequest(new Uri("https://paste.fitgirl-repacks.site/?fixture#-example"), "datanodes.to");
        var token = TestContext.Current.CancellationToken;
        var issue = await Assert.ThrowsAsync<FileListException>(() => source.ReadFileListAsync(request, token));
        Assert.Equal(FileListIssue.NeedsBrowser, issue.Issue);
        var wrong = request with { Links = "https://fuckingfast.co/synthetic#demo.zip" };
        issue = await Assert.ThrowsAsync<FileListException>(() => source.ReadFileListAsync(wrong, token));
        Assert.Equal(FileListIssue.NoMatchingLinks, issue.Issue);
    }

    [Fact]
    public async Task IncompleteSplitArchiveIsRejectedBeforeTheHostIsContacted()
    {
        using var fit = new FitGirlSource(new Stub((_, _) => Markup("""
            <textarea>https://datanodes.to/test1/book.part01.rar
            https://datanodes.to/test3/book.part03.rar</textarea>
            """)));
        var error = await Assert.ThrowsAsync<FileListException>(() => fit.ReadFileListAsync(
            new(new Uri("https://paste.fitgirl-repacks.site/fixture"), "datanodes.to"), TestContext.Current.CancellationToken));
        Assert.Equal(FileListIssue.MissingPart, error.Issue);
    }

    [Fact]
    public async Task PublicDownloadFormUsesOnlyTheSelectedButtonAndTheProvidedFormValues()
    {
        var calls = 0;
        using var fit = new FitGirlSource(new Stub((request, text) =>
        {
            calls++;
            if (request.Method == HttpMethod.Get) return Markup("""
                <form method="post" action="/fixture">
                <input type="hidden" name="op" value="download2">
                <input type="hidden" name="id" value="test">
                <input type="submit" name="get" value="Download">
                <input type="submit" name="other" value="Other"></form>
                """);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("op=download2&id=test&get=Download", text);
            return Json("""{"url":"https://cdn.datanodes.to/fixture.zip"}""");
        }));
        var direct = await fit.ResolveAsync(new Uri("https://datanodes.to/fixture"), TestContext.Current.CancellationToken);
        Assert.Equal("cdn.datanodes.to", direct.Host);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SteamRipMatchesTitlesPrioritizesBzzhrAndBindsTheDigestToTheDownload()
    {
        const string listing = """
            <link rel="canonical" href="https://steamrip.com/orbit/"><h1>Orbit Breaker Free Download (v1)</h1>
            <article><p>GOFILE</p><a href="https://gofile.io/d/test">DOWNLOAD HERE</a>
            <p>BZZHR</p><a href="https://bzzhr.to/synthetic">DOWNLOAD HERE</a>
            <p>Fileditch</p><a href="https://fileditch.com/test.zip">Download here</a></article>
            """;
        var digest = new string('A', 64);
        using var source = new SteamRIPSource(new Stub((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "steamrip.com") return Post("steamrip.com", listing);
            Assert.Equal("bzzhr.to", uri.Host);
            if (uri.AbsolutePath == "/synthetic/download")
            {
                Assert.True(request.Headers.Contains("HX-Request"));
                var redirect = Markup("");
                redirect.Headers.Add("HX-Redirect", "https://cdn.example.org/temporary");
                return redirect;
            }
            return Markup($"""
                <h1>Demo archive.rar</h1><a hx-get="/synthetic/download">Download File</a>
                <div>SHA-256: <code>{digest}</code></div>
                """);
        }));
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(await source.SearchAsync("Orbit Breaker 2", token));
        var game = Assert.Single(await source.SearchAsync("Orbit Breaker", token));
        Assert.Equal(["BZZHR", "GoFile", "Fileditch"], game.Alternatives.Select(o => o.Label));
        var saved = source.ReadListing("Orbit Breaker", listing);
        Assert.Equal(game.Alternatives, saved.Alternatives);
        Assert.Throws<InvalidDataException>(() => source.ReadListing("Unrelated", listing));
        var file = Assert.Single(await source.FilesAsync(game.Alternatives[0].Target, token));
        Assert.Equal("Demo archive.rar", file.Name);
        Assert.Equal(digest, file.Sha256);
        Assert.Equal("cdn.example.org", (await source.ResolveAsync(file.Page, token)).Host);
    }

    [Fact]
    public async Task SteamRipResolvesAPublicBzzhrPageWithoutOpeningTheBrowser()
    {
        var digest = new string('A', 64);
        using var source = new SteamRIPSource(new Stub((request, _) =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("bzzhr.to", uri.Host);
            if (uri.AbsolutePath == "/download")
            {
                Assert.True(request.Headers.Contains("HX-Request"));
                var redirect = Markup("");
                redirect.Headers.Add("HX-Redirect", "https://cdn.example.org/file");
                return redirect;
            }
            return Markup($"""
                <h1>Demo archive.rar</h1><a hx-get="/download">Download File</a>
                <div>SHA-256: <code>{digest}</code></div>
                """);
        }));
        var broker = new VerificationBroker();
        source.Connect(broker);
        var direct = await source.ResolveAsync(new Uri("https://bzzhr.to/synthetic"),
            TestContext.Current.CancellationToken);
        Assert.Equal("https://cdn.example.org/file", direct.AbsoluteUri);
        Assert.Empty(broker.BrowserRequests);
    }

    [Fact]
    public async Task SteamRipFallsBackToTheBrowserWhenPublicBzzhrFlowHasNoButton()
    {
        using var source = new SteamRIPSource(new Stub((_, _) => Markup("<h1>Demo archive.rar</h1>")));
        var broker = new VerificationBroker { BrowserSolved = true, BrowserData = "https://cdn.example.org/file" };
        source.Connect(broker);
        var direct = await source.ResolveAsync(new Uri("https://bzzhr.to/synthetic"),
            TestContext.Current.CancellationToken);
        Assert.Equal("https://cdn.example.org/file", direct.AbsoluteUri);
        var request = Assert.Single(broker.BrowserRequests);
        Assert.Contains("a[hx-get]", request.Script);
        Assert.Contains("solve", broker.Operations);
    }

    [Fact]
    public async Task MissingChecksumOrAChallengeDoesNotReturnAFile()
    {
        var token = TestContext.Current.CancellationToken;
        using var steam = new SteamRIPSource(new Stub((_, _) => Markup("<h1>Demo.rar</h1>")));
        await Assert.ThrowsAsync<InvalidDataException>(() => steam.FilesAsync(new Uri("https://bzzhr.to/fixture"), token));
        using var fit = new FitGirlSource(new Stub((_, _) => Markup("<html>Sign in</html>")));
        var error = await Assert.ThrowsAsync<PluginFailureException>(() => fit.ResolveAsync(new Uri("https://datanodes.to/demo"), token));
        Assert.Equal(PluginFailure.NoFile, error.Reason);
    }
}
