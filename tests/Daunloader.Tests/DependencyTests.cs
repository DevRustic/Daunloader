using Daunloader.Hosting;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

public sealed partial class DependencyTests
{
    private static PluginRelease Entry(string name, bool service, params ServiceDependency[] needs) =>
        new(name, "Example", "1.0.0", 5, "Example", "Test release", new string('A', 64),
            Access: new() { Service = service, Requires = needs });

    [Fact]
    public void RequiredServicesComeFirstOnceAndOptionalOnesAreSkipped()
    {
        var helper = Entry("org.fixture.helper", true);
        var extra = Entry("org.fixture.optional", true);
        var middle = Entry("org.fixture.middle", true, new ServiceDependency(helper.Id, "1.0.0"));
        var a = Entry("org.fixture.first", false, new(middle.Id, "1.0.0"), new(extra.Id, "1.0.0", Optional: true));
        var b = Entry("org.fixture.last", false, new ServiceDependency(helper.Id, "1.0.0"));
        PluginRelease[] catalog = [a, b, helper, middle, extra];
        Assert.Equal([helper, middle, a, b], PluginGraph.Plan([], catalog, [a, b]));
        Assert.Equal([a], PluginGraph.Plan([helper, middle], catalog, [a]));
        Assert.Throws<InvalidDataException>(() => PluginGraph.Plan([], [a], [a]));
    }

    [Fact]
    public void RejectCyclesAndBreakingServiceUpdates()
    {
        var a = Entry("org.fixture.a", true, new ServiceDependency("org.fixture.b", "1.0.0"));
        var b = Entry("org.fixture.b", true, new ServiceDependency(a.Id, "1.0.0"));
        Assert.Throws<InvalidDataException>(() => PluginGraph.Plan([], [a, b], [a]));
        var old = Entry("org.fixture.helper", true);
        var consumer = Entry("org.fixture.client", false, new ServiceDependency(old.Id, "1.0.0", "2.0.0"));
        var next = old with { Version = "2.0.0" };
        Assert.Throws<InvalidDataException>(() => PluginGraph.Plan([old, consumer], [next], [next]));
        Assert.Throws<InvalidDataException>(() => PluginGraph.Plan([], [consumer, next], [consumer]));
    }

    [Fact]
    public void BrokerUsesExactHttpsDomainsAndRejectsPrivateAddresses()
    {
        var access = new PluginAccess { Domains = ["images.example.org"] };
        Assert.True(NetworkBroker.Allowed(access, new Uri("https://images.example.org/a")));
        foreach (var url in new[] { "http://images.example.org/", "https://images.example.org:8443/",
            "https://images.example.org.attacker.invalid/", "https://user@images.example.org/" })
            Assert.False(NetworkBroker.Allowed(access, new Uri(url)));
        foreach (var ip in new[] { "127.0.0.1", "10.1.2.3", "::1", "::ffff:192.168.0.1", "169.254.169.254" })
            Assert.False(NetworkBroker.Public(System.Net.IPAddress.Parse(ip)));
        Assert.Throws<InvalidDataException>(() => SignedChannel.CheckAccess(access with { Service = true }));
    }

    [Fact]
    public void SharedWebValidationKeepsBrowserLimitsOutOfPluginRules()
    {
        var page = new Uri("https://images.example.org/path");
        Assert.True(WebUrl.IsPublicHttps(page));
        Assert.True(WebUrl.IsBrowserAddress(page));
        foreach (var url in new[] { "http://images.example.org/", "https://images.example.org:8443/",
            "https://user@images.example.org/", "https://localhost/path", "https://printer.local/path",
            "https://127.0.0.1/path", "https://example/path" })
        {
            var address = new Uri(url);
            Assert.False(WebUrl.IsPublicHttps(address));
            Assert.False(WebUrl.IsBrowserAddress(address));
        }
        var longAddress = new Uri("https://images.example.org/" + new string('a', 2040));
        Assert.True(WebUrl.IsPublicHttps(longAddress));
        Assert.False(WebUrl.IsBrowserAddress(longAddress));
        Assert.False(WebUrl.IsBrowserAddress(null));
        var access = new PluginAccess { Browser = true, Domains = ["images.example.org"] };
        Assert.True(NetworkBroker.BrowserAllowed(access, page));
        Assert.False(NetworkBroker.BrowserAllowed(access with { Browser = false }, page));
        Assert.False(NetworkBroker.BrowserAllowed(access, longAddress));
    }

    [Fact]
    public void SourceDiagnosticsKeepResponseFactsAndDropPrivateFields()
    {
        using var temp = new TestDirectory();
        var log = new RecoveryLog(temp.Paths);
        var access = new PluginAccess { Downloads = true, Domains = ["files.example.org"] };
        var request = new WebRequest("https://files.example.org/secret-path?key=private#fragment", "GET",
            new() { ["Authorization"] = ["private"] }, "private"u8.ToArray(), "private");
        var response = new WebResponse(403, new() { ["Set-Cookie"] = ["private"] },
            "private"u8.ToArray(), "text/html; charset=private");
        log.RecordSourceResponse("fixture.source", access, "resolve", request, response, 125);
        log.RecordSourceResponse("fixture.source", access, "sources", request, response with { ContentType = "private" }, 10);
        log.RecordSourceResponse("fixture.source", access, "files", request, null, 3);
        log.RecordSourceResponse("fixture.source", access, "test", request, response, 10);
        log.RecordSourceResponse("fixture.source", access, "resolve", request with { Url = "https://unknown.invalid/" }, response, 10);
        log.RecordSourceResponse("fixture.source", access with { Downloads = false }, "resolve", request, response, 10);
        var rows = File.ReadAllLines(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Equal(3, rows.Length);
        Assert.Contains("plugin=fixture.source stage=resolve host=files.example.org method=GET http=403 type=html response_bytes=7 elapsed_ms=125", rows[0]);
        Assert.Contains("type=other", rows[1]);
        Assert.Contains("result=no-response", rows[2]);
        foreach (var secret in new[] { "private", "https://", "secret-path", "fragment", "unknown.invalid", "Set-Cookie", "Authorization" })
            Assert.DoesNotContain(secret, string.Join('\n', rows));
    }

    [Fact]
    public void BrokerOnlyForwardsTheKnownChallengeSignal()
    {
        using var response = new HttpResponseMessage();
        response.Headers.Add("Set-Cookie", "fixture=value");
        response.Headers.Add("CF-Mitigated", "unknown");
        Assert.Empty(NetworkBroker.ResponseHeaders(response.Headers));
        response.Headers.Add("CF-Mitigated", "challenge");
        var header = Assert.Single(NetworkBroker.ResponseHeaders(response.Headers));
        Assert.Equal("cf-mitigated", header.Key);
        Assert.Equal("challenge", Assert.Single(header.Value));
    }
}
