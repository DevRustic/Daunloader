using System.IO.Compression;
using System.Text.Json;
using Daunloader.Hosting;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

public sealed partial class DependencyTests
{
    [Fact]
    public void UpdatingOneSourceKeepsTheInstalledTextServiceForOlderSources()
    {
        var titles = Entry("org.daunloader.listingtext", true) with { Version = "1.1.0" };
        var browser = Entry("org.daunloader.browseraccess", true) with { Version = "1.4.1" };
        var old = Entry("org.daunloader.steamrip", false, new(titles.Id, "1.1.0", "2.0.0"), new(browser.Id, "1.3.0", "2.0.0"));
        var other = old with { Id = "org.daunloader.fitgirl" };
        var next = Entry(old.Id, false, new ServiceDependency(browser.Id, "1.3.0", "2.0.0")) with { Version = "1.8.3" };
        PluginRelease[] catalog = [next, browser];
        Assert.Equal([next], PluginGraph.PlanAutomatic([old, other, titles, browser], catalog));
        Assert.Throws<InvalidDataException>(() => PluginGraph.Plan([old, other, browser], catalog, [next]));
    }

    [Fact]
    public void OfflineSearchCleansTitlesWithoutCallingAService()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var catalog = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin"))).Catalog();
        var consumer = catalog.Single(r => r.Id == "org.daunloader.steamrip");
        var browser = catalog.Single(r => r.Id == "org.daunloader.browseraccess");
        Assert.Single(consumer.Access!.Requires);
        Assert.True(PluginGraph.Needs(consumer, browser.Id));
        using var access = new WorkerClient(ReadPackage(path, browser), browser.Access, new Dictionary<string, WorkerClient>());
        using var process = WorkerProcess.Start(consumer.Id);
        using var timer = new Timer(_ => process.Stop(), null, 12000, Timeout.Infinite);
        Message.Send(process.Output, "load", ReadPackage(path, consumer, browser.Id));
        Assert.Equal("ok", Message.Receive(process.Input).Method);
        Message.Send(process.Output, "sources", "One & Two");
        var query = Message.Receive(process.Input);
        Assert.Equal("network", query.Method);
        var endpoint = new Uri(query.Get<WebRequest>().Url);
        Assert.True(NetworkBroker.Allowed(consumer.Access, endpoint));
        var json = """[{"link":"https://steamrip.com/offline-fixture","title":{"rendered":"One  &amp; Two"},"content":{"rendered":"<p>Example</p>"}}]""";
        Message.Send(process.Output, "ok", new WebResponse(200, [], System.Text.Encoding.UTF8.GetBytes(json), "application/json"));
        var result = Message.Receive(process.Input);
        Assert.Equal("ok", result.Method);
        Assert.Equal("One & Two", Assert.Single(result.Get<SourceResult[]>()).Title);

        Message.Send(process.Output, "sources", "One & Two");
        Assert.Equal("network", Message.Receive(process.Input).Method);
        Message.Send(process.Output, "ok", new WebResponse(503, new() { ["cf-mitigated"] = ["challenge"] }, [], "text/html"));
        var check = Message.Receive(process.Input);
        Assert.Equal("service", check.Method);
        var assessment = check.Get<ServiceCall>();
        Assert.Equal(browser.Id, assessment.Id);
        Message.Send(process.Output, "ok", access.Call<string>("service", assessment));
        var reply = ReceiveOfflineResult(process, browser.Id);
        Assert.Equal("ok", reply.Method);
        var fallback = Assert.Single(reply.Get<SourceResult[]>());
        Assert.Equal(SourceAction.Page, fallback.Action);
        Assert.Equal(SourceAction.ImportListing, Assert.Single(fallback.Alternatives).Action);
    }

    // These fixtures have no browser. Return the host's refusal if a provider asks for one.
    private static Message ReceiveOfflineResult(WorkerProcess worker, string browserId)
    {
        var reply = Message.Receive(worker.Input);
        if (reply.Method != "service") return reply;
        DenyBrowser(worker, reply.Get<ServiceCall>(), browserId);
        return Message.Receive(worker.Input);
    }

    private static void DenyBrowser(WorkerProcess worker, ServiceCall request, string browserId)
    {
        Assert.Equal(browserId, request.Id);
        Assert.Equal("solve", request.Operation);
        Message.Send(worker.Output, "failure", PluginFailure.NeedsBrowser);
    }

    private static PackageData ReadPackage(string path, PluginRelease release, params string[] services)
    {
        using var zip = ZipFile.OpenRead(Path.Combine(path, release.FileName));
        var files = zip.Entries.ToDictionary(e => e.Name, e =>
        {
            using var stream = e.Open();
            var data = new byte[e.Length];
            stream.ReadExactly(data);
            return data;
        });
        using var manifest = JsonDocument.Parse(files["manifest.json"]);
        return new(release.Id, manifest.RootElement.GetProperty("entryAssembly").GetString()!, files, services);
    }

    // Synthetic v2 messages generated independently with Node crypto and zlib, using bytes 0..31 as the test secret.
    private const string RawDeflate = """{"status":0,"v":2,"adata":[["+Pj4+Pj4+Pj4+Pj4+Pj4+A==","dW5pdFRlc3Q=",100000,256,128,"aes","gcm","zlib"],"markdown",0,0],"ct":"EQ+2fEZ3RR/jiEmSsbEqXcEvhk/7Bh1oBClODlPN4tUr9qneBMqywUD9+X8sj9QWt4JbjyLV2TXHHORA1L/D0tpjqNP0kmTdwUxXGpG7p+8Mbosn7zT2iw6funZEG4VseaLGv/ZO1KKOai0GAr3eDYGQb4jYv8gG3FTUkgwY8TUkkIQ5PJOgeBiROSefc7ZAfclRcaXp9Y4awKG2j1g2Juwzmh7hqD21CQjqltyaOwaEtqOxomHCJhnjzjoSOQKuS3orPfZw3vYN9AdAmIGjV0z0Icl/sDPVf30yEe9U1SZZEMtlCjGpLDZPZ5yH+QDmYm92LcSEQFr/x79AaqzWYavyIyauuOBnGJ2NN+2FloPfXTlkZ3uOTgfe05tX/BM1GcJwtutKMHVpYBsSYX5BeeJSG/kxw2PKzVxmjEO+P5CaO3VxD+Yk7TG/O2cVuQdDVVr3ngxvPO3BqwGPaVZ71j6Ao5Rfugon/+GCBQ=="}""";
    private const string WrappedDeflate = """{"status":0,"v":2,"adata":[["+fn5+fn5+fn5+fn5+fn5+Q==","dW5pdFRlc3Q=",100000,256,128,"aes","gcm","zlib"],"markdown",0,0],"ct":"1PUyL4uqleWbTXVj1BOMhFEFYnOigsBP8tapJPbBXOAbq44OseChQBMx0A8+4CWX/F/liAnSiBA24NX/axpGJ+4Prxzr3kCFIzoighsVR+bIlcz/s8fIH9VJvL9BFOkVlQkDzdJqn+TW3T7lUCyHYQTS86AYo2RmjO7zpMQa2Z1qP6pYmqV+7xiExtSE7yM3HGcZkCksK37QN/bFnCpXXz64ZlH1o1TN2AkIlvWdVYEhg0RzjB23L/sfBFgTaYy0L3XUv198PGaCazYLuZiL+RpyVsvirL372HDu6wB6bb74a9SR7mSqvcIqj0OImYL7gck0DI8oNYW6h5Jkx9/kO8QjBMASUb9DW1G1N16v+zsGmVZq44gxe7fCqSWcFHOMkXj5RVxWqVd9lis0ZFchmJyJyOfKKKzMw6PcMF59OwxUcL/oajWeRIY9WneMHxH4yxmKw2BF1T5DC/Oapw6ZgeM80uzCKR6FYN2cUfgSxog9OQ=="}""";

    [Theory]
    [InlineData("fuckingfast.co", false)]
    [InlineData("datanodes.to", true)]
    public void WorkerReadsSharedListsLocallyAndReportsErrorsWithoutLeakingFragments(string host, bool wrapped)
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var plugin = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")))
            .Catalog().Single(r => r.Id == "org.daunloader.fitgirl");
        using var process = WorkerProcess.Start(plugin.Id);
        using var timer = new Timer(_ => process.Stop(), null, 20000, Timeout.Infinite);
        Message.Send(process.Output, "load", ReadPackage(path, plugin));
        Assert.Equal("ok", Message.Receive(process.Input).Method);

        var page = new Uri("https://paste.fitgirl-repacks.site/?0000000000000000#1thX6LZfHDZZKUs92febYZhYRcXddmzfzF2NvTkPNE");
        var request = new FileListRequest(page, host);
        var content = wrapped ? WrappedDeflate : RawDeflate;
        var result = ReadList(content);
        Assert.Equal("ok", result.Method);
        var files = result.Get<SourceFile[]>();
        Assert.Equal(18, files.Count(f => f.OptionalGroup == null));
        Assert.Equal(["fg-optional-extra", "fg-selective-demo-vo"], files.Skip(18).Select(f => f.OptionalGroup));
        Assert.All(files, f =>
        {
            Assert.Equal(host, f.Page.Host);
            Assert.Empty(f.Page.Fragment);
        });
        var invalid = ReadList(content.Replace("markdown", "plaintext", StringComparison.Ordinal));
        Assert.Equal("listIssue", invalid.Method);
        Assert.Equal(FileListIssue.Unreadable, invalid.Get<FileListIssue>());
        Message.Send(process.Output, "fileList", request with { Links = "https://datanodes.to/synthetic/archive.part02.rar" });
        var error = Message.Receive(process.Input);
        Assert.Equal("listIssue", error.Method);
        Assert.Equal(wrapped ? FileListIssue.MissingPart : FileListIssue.NoMatchingLinks, error.Get<FileListIssue>());

        Message ReadList(string body)
        {
            Message.Send(process.Output, "fileList", request);
            var query = Message.Receive(process.Input);
            Assert.Equal("network", query.Method);
            var web = query.Get<WebRequest>();
            Assert.Equal(page.GetLeftPart(UriPartial.Query), web.Url);
            Assert.Equal("application/json", Assert.Single(web.Headers["Accept"]));
            Message.Send(process.Output, "ok", new WebResponse(200, [], System.Text.Encoding.UTF8.GetBytes(body), "application/json"));
            return Message.Receive(process.Input);
        }
    }

    [Fact]
    public async Task SignedWorkerImportsTorrentRowsAndGroupsMultipartSelectionsOffline()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        var feed = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var installer = new CatalogInstaller(feed, temp.Paths, state);
        var release = feed.Catalog().Single(r => r.Id == "org.daunloader.fitgirl");
        foreach (var item in installer.Plan([release])) installer.Install(item, true);
        using var handle = installer.OpenProvider(state.Plugins().Single(p => p.Id == release.Id));
        Assert.NotNull(handle);
        var importer = handle.Provider.Capability<IListingImporter>();
        var reader = handle.Provider.Capability<IFileListReader>();
        Assert.NotNull(importer);
        Assert.NotNull(reader);

        var listing = importer.ReadListing("Orbit", """
            <link rel="canonical" href="https://fitgirl-repacks.site/offline">
            <article><h1>Orbit</h1><ul><li>
              <a href="https://1337x.to/torrent/42/">1337x</a> / <a href="https://example.invalid/kat">KAT</a>
              <a href="magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567">magnet</a>
            </li></ul></article>
            """);
        Assert.Equal(SourceAction.Magnet, Assert.Single(listing.Alternatives).Action);
        var list = new FileListRequest(new Uri("https://paste.fitgirl-repacks.site/offline"), "datanodes.to", """
            https://datanodes.to/main/orbit.rar
            https://datanodes.to/first/setup-fitgirl-selective-demo.bin.part1.rar
            https://datanodes.to/second/setup-fitgirl-selective-demo.bin.part2.rar
            """);
        var files = await reader.ReadFileListAsync(list, TestContext.Current.CancellationToken);
        Assert.Equal(3, files.Count);
        Assert.Null(files[0].OptionalGroup);
        Assert.NotNull(files[1].OptionalGroup);
        Assert.Equal(files[1].OptionalGroup, files[2].OptionalGroup);
    }

    [Fact]
    public async Task OneApprovedPackageDownloadsAllEighteenPublicFilesThroughTheSignedWorker()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var plugin = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")))
            .Catalog().Single(r => r.Id == "org.daunloader.fitgirl");
        using var worker = WorkerProcess.Start(plugin.Id);
        using var timer = new Timer(_ => worker.Stop(), null, 30000, Timeout.Infinite);
        Message.Send(worker.Output, "load", ReadPackage(path, plugin));
        Assert.Equal("ok", Message.Receive(worker.Input).Method);
        var links = Enumerable.Range(1, 18).Select(i => $"https://fuckingfast.co/mock-{i}#sample.part{i:D2}.rar");
        var list = new FileListRequest(new Uri("https://paste.fitgirl-repacks.site/offline"), "fuckingfast.co",
            string.Join('\n', links.Append("https://fuckingfast.co/extra#fg-optional-demo.bin")));
        Message.Send(worker.Output, "fileList", list);
        var required = Message.Receive(worker.Input).Get<SourceFile[]>().Where(f => f.OptionalGroup == null).ToArray();
        Assert.Equal(18, required.Length);
        var lookups = 0;
        Task<Uri> Resolve(string id, Uri page, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(plugin.Id, id);
            Message.Send(worker.Output, "resolve", page);
            var request = Message.Receive(worker.Input);
            Assert.Equal("network", request.Method);
            Assert.Equal(page.AbsoluteUri, request.Get<WebRequest>().Url);
            var target = "/files" + page.AbsolutePath;
            var html = Version.Parse(plugin.Version) >= new Version(1, 8, 1)
                ? $"<a href='{target}' aria-label='Download file'><svg></svg></a>"
                : $"<a href='{target}'>Download</a>";
            Message.Send(worker.Output, "ok", new WebResponse(200, [], System.Text.Encoding.UTF8.GetBytes(html), "text/html"));
            var response = Message.Receive(worker.Input);
            Assert.Equal("ok", response.Method);
            lookups++;
            return Task.FromResult(response.Get<Uri>());
        }

        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        using var queue = new DownloadScheduler(state, 3, new OfflineParts(), resolve: Resolve);
        queue.AddPackage(required.Select(f => new Daunloader.Core.DownloadItem(f.Page, f.Sha256, f.Name)).ToArray(),
            temp.Paths.Root, "Demo", plugin.Id);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (queue.Current.Any(j => j.Pending)) await Task.Delay(20, deadline.Token);
        Assert.Equal(18, lookups);
        Assert.Single(state.Jobs().GroupBy(j => j.PackageId));
        Assert.Equal(18, state.Jobs().Count);
        Assert.All(state.Jobs(), job =>
        {
            Assert.Equal(Daunloader.Core.JobState.Completed, job.State);
            Assert.NotNull(job.Sha256);
            var file = required.Single(f => f.Name == job.Name);
            Assert.Equal("/files" + file.Page.AbsolutePath, File.ReadAllText(job.FilePath));
        });
    }

    private sealed class OfflineParts : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath)
            });
    }

    [Fact]
    public async Task ResolveKeepsKnownFailuresDistinctFromWorkerExits()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var catalog = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin"))).Catalog();
        var plugin = catalog.Single(r => r.Id == "org.daunloader.fitgirl");
        var browser = catalog.Single(r => r.Id == "org.daunloader.browseraccess");
        using var verifier = new WorkerClient(ReadPackage(path, browser), browser.Access,
            new Dictionary<string, WorkerClient>());
        var package = ReadPackage(path, plugin, browser.Id);
        var identifiesMirrorRequests = Version.Parse(plugin.Version) >= new Version(1, 7, 1);
        var structured = Version.Parse(plugin.Version) >= new Version(1, 8, 0);
        var pageAssessment = Version.Parse(plugin.Version) >= new Version(1, 9, 0);
        var page = new Uri("https://fuckingfast.co/offline-test");
        // A broker refusal must fail locally, with no outgoing network request.
        using var client = new WorkerClient(package, plugin.Access! with { Domains = [] }, new Dictionary<string, WorkerClient>());
        var refusal = await Assert.ThrowsAsync<ResolutionException>(() => client.InvokeAsync<Uri>("resolve", page, CancellationToken.None));
        Assert.Equal(ResolutionIssue.Denied, refusal.Issue);

        using var worker = WorkerProcess.Start(plugin.Id);
        using var timer = new Timer(_ => worker.Stop(), null, 16000, Timeout.Infinite);
        Message.Send(worker.Output, "load", package);
        Assert.Equal("ok", Message.Receive(worker.Input).Method);
        foreach (var host in new[] { "fuckingfast.co", "datanodes.to" })
        {
            var file = new Uri($"https://{host}/offline-test");
            var missing = Resolve(file, 200, "<p>File unavailable</p>");
            if (missing.Method == "failure") Assert.Equal(PluginFailure.NoFile, missing.Failure().Reason);
            else
            {
                Assert.Equal("resolveIssue", missing.Method);
                Assert.Equal(ResolutionIssue.NoLink, missing.Get<ResolutionIssue>());
            }
            if (identifiesMirrorRequests)
            {
                var refused = Resolve(file, 403, "private", "Blocked");
                if (pageAssessment)
                {
                    Assert.Equal("resolveIssue", refused.Method);
                    Assert.Equal(ResolutionIssue.BrowserRequired, refused.Get<ResolutionIssue>());
                }
                else
                {
                    Assert.Equal("error", refused.Method);
                    Assert.Equal(403, refused.Get<int>());
                }
            }
            var blocked = Resolve(file, 403, "private", "Verify", challenge: true);
            Assert.Equal(ResolutionIssue.BrowserRequired, blocked.Get<ResolutionIssue>());
            var limited = Resolve(file, 429, "private", "Retry");
            Assert.Equal("error", limited.Method);
            Assert.Equal(429, limited.Get<int>());
            var ok = Resolve(file, 200, "<a href='/download/example'>Download</a>");
            Assert.Equal("ok", ok.Method);
            Assert.Equal("/download/example", ok.Get<Uri>().AbsolutePath);
        }

        Message Resolve(Uri uri, int status, string body, string? decision = null, bool challenge = false)
        {
            Message.Send(worker.Output, "resolve", uri);
            var request = Message.Receive(worker.Input);
            Assert.Equal("network", request.Method);
            if (identifiesMirrorRequests)
            {
                var headers = request.Get<WebRequest>().Headers;
                Assert.Contains("text/html", headers["Accept"]);
                Assert.Equal($"Daunloader-FitGirl/{plugin.Version}", Assert.Single(headers["User-Agent"]));
            }
            var response = new WebResponse(status, [], System.Text.Encoding.UTF8.GetBytes(body), "text/html");
            if (challenge) response.Headers.Add("cf-mitigated", ["challenge"]);
            Message.Send(worker.Output, "ok", response);
            var call = Message.Receive(worker.Input);
            if (call.Method != "service")
            {
                Assert.False(structured && decision != null);
                return call;
            }
            var assessment = call.Get<ServiceCall>();
            Assert.Equal(browser.Id, assessment.Id);
            if (assessment.Operation == "solve")
            {
                DenyBrowser(worker, assessment, browser.Id);
                return Message.Receive(worker.Input);
            }
            var answer = verifier.Call<string>("service", assessment);
            if (pageAssessment)
            {
                Assert.Equal("assess", assessment.Operation);
                Assert.Equal(status == 429 ? "Wait" : "Browser", answer);
            }
            else if (structured)
            {
                Assert.Equal("classify-file", assessment.Operation);
                using var parsed = JsonDocument.Parse(answer);
                Assert.Equal(decision, parsed.RootElement.GetProperty("action").GetString());
            }
            Message.Send(worker.Output, "ok", answer);
            return ReceiveOfflineResult(worker, browser.Id);
        }
    }

    [Fact]
    public void TwoConsumersShareOneSignedServiceAndBlockItsRemoval()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        var feed = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var installer = new CatalogInstaller(feed, temp.Paths, state);
        var consumers = feed.Catalog().Where(r => r.Access?.Requires.Length > 0).ToArray();
        Assert.Equal(2, consumers.Length);
        Assert.Throws<InvalidDataException>(() => installer.Install(consumers[0], true));
        var plan = installer.Plan(consumers);
        Assert.Equal(3, plan.Length);
        foreach (var release in plan) installer.Install(release, true);
        var installed = state.Plugins();
        var dependency = Assert.Single(plan, p => p.Access!.Service);
        Assert.Equal("org.daunloader.browseraccess", dependency.Id);
        using var first = installer.OpenProvider(installed.Single(p => p.Id == consumers[0].Id));
        using var second = installer.OpenProvider(installed.Single(p => p.Id == consumers[1].Id));
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(1, installer.SharedCount);
        foreach (var provider in new[] { first.Provider, second.Provider })
        {
            Assert.NotNull(provider.Capability<IListingImporter>());
            Assert.Equal(provider.Id == "org.daunloader.fitgirl", provider.Capability<IFileListReader>() != null);
            Assert.Null(provider.Capability<IGameSourceSearch>());
            Assert.Null(provider.Capability<ISourceWorkflow>());
        }
        Assert.Throws<InvalidOperationException>(() => installer.Remove(installed.Single(p => p.Id == dependency.Id), new ProviderSettings(temp.Paths)));
        first.Dispose();
        Assert.Equal(1, installer.SharedCount);
        second.Dispose();
        Assert.Equal(0, installer.SharedCount);

    }
}
