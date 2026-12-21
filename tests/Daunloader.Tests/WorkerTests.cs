using Daunloader.Hosting;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

public sealed class WorkerTests
{
    private static WorkerClient OpenDemo(PluginAccess? access = null, int? apiVersion = null)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "workflow");
        var package = new PluginPackage(Directory.GetFiles(root)
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes));
        var manifest = PluginLoader.Validate(package);
        return new WorkerClient(new(manifest.Id, manifest.EntryAssembly, package.Snapshot(), []),
            access ?? manifest.Access, new Dictionary<string, WorkerClient>(), apiVersion ?? manifest.ApiVersion);
    }

    [Fact]
    public async Task WorkflowResumesWithValidatedChoicesInANewWorker()
    {
        var token = TestContext.Current.CancellationToken;
        WorkflowRequest review;
        using (var worker = OpenDemo())
        {
            var source = RemoteProvider.Create(worker);
            Assert.Equal(SourceFeatures.Workflow | SourceFeatures.GameSearch, worker.Info.Features);
            Assert.Null(source.Capability<IListingImporter>());
            Assert.Null(source.Capability<IFileListReader>());
            Assert.Same(source, source.Capability<IPackageSource>());
            var search = Assert.IsAssignableFrom<IGameSourceSearch>(source.Capability<IGameSourceSearch>());
            var game = new GameQuery("Translated title", null, null, 2026, [new("Example Store", "42")]);
            var result = Assert.Single(await search.FindAsync(game, token));
            Assert.Equal(SourceAction.Workflow, result.Action);
            var workflow = Assert.IsAssignableFrom<ISourceWorkflow>(source.Capability<ISourceWorkflow>());
            var choose = new WorkflowRequest(result.ActionId!, result.Target, result.Title, result.SourceKey);
            var prompt = await workflow.ContinueAsync(choose, token);
            var field = Assert.Single(prompt.Fields);
            Assert.Equal(SettingKind.Choice, field.Kind);
            Assert.True(field.Accepts("Linux"));
            review = choose with
            {
                Action = Assert.Single(prompt.Actions).ActionId!,
                State = prompt.State,
                Values = new Dictionary<string, string> { [field.Key] = "Linux" }
            };
        }

        using var reopened = OpenDemo();
        var provider = RemoteProvider.Create(reopened);
        var continuation = Assert.IsAssignableFrom<ISourceWorkflow>(provider.Capability<ISourceWorkflow>());
        var invalid = await Assert.ThrowsAsync<PluginFailureException>(() =>
            continuation.ContinueAsync(review with { State = "other" }, token));
        Assert.Equal(PluginFailure.InvalidResponse, invalid.Reason);
        var files = (await continuation.ContinueAsync(review, token)).Files;
        Assert.Equal("Orbit-Linux.zip", Assert.Single(files, f => f.OptionalGroup == null).Name);
        Assert.Equal("Guide.pdf", Assert.Single(files, f => f.OptionalGroup == "Guide").Name);
    }

    [Fact]
    public async Task SourceCapabilitiesRespectPermissionsAndReportOnlyKnownFailureCodes()
    {
        Assert.Throws<InvalidDataException>(() => OpenDemo(new PluginAccess()));
        Assert.Throws<InvalidDataException>(() => OpenDemo(apiVersion: 6));
        using var worker = OpenDemo();
        var source = Assert.IsAssignableFrom<IPackageSource>(RemoteProvider.Create(worker));
        var url = new Uri("https://example.invalid/other?token=private");
        var problem = await Assert.ThrowsAsync<PluginFailureException>(() =>
            source.ResolveAsync(url, TestContext.Current.CancellationToken));
        Assert.Equal(PluginFailure.NoFile, problem.Reason);
        var failure = TransferFailure.Describe(new HttpTransfer(), problem);
        Assert.False(failure.Transient);
        Assert.Contains("Plugin.NoFile", failure.Code);
        Assert.DoesNotContain("private", failure.Detail);
        Assert.True(TransferFailure.Describe(new HttpTransfer(), new PluginFailureException(PluginFailure.Timeout)).Transient);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.SearchAsync("Orbit", canceled.Token));
        Assert.Single(await source.SearchAsync("Orbit", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void MetadataWorkerReturnsArtworkWithResultsWithoutFetchingImages()
    {
        using var worker = WorkerProcess.Start("fixture.metadata");
        using var timer = new Timer(_ => worker.Stop(), null, 12000, Timeout.Infinite);
        var file = Path.Combine(AppContext.BaseDirectory, "igdb", "IGDB.dll");
        Message.Send(worker.Output, "load", new PackageData("org.daunloader.igdb", "IGDB.dll",
            new() { ["IGDB.dll"] = File.ReadAllBytes(file) }, []));
        Assert.Equal("games", Message.Receive(worker.Input).Get<Description>().Kind);
        Message.Send(worker.Output, "configure", new { clientId = "fixture", secret = "fixture" });
        Assert.Equal("ok", Message.Receive(worker.Input).Method);
        Message.Send(worker.Output, "search", new object[] { "Example", false });
        Reply("id.twitch.tv", """{"access_token":"fixture","expires_in":600}""");
        Reply("api.igdb.com", """[{"id":7,"name":"Example","cover":{"image_id":"example"}}]""");
        var batch = Message.Receive(worker.Input).Get<GameBatch>();
        Assert.Equal("Example", Assert.Single(batch.Games).Title);
        Assert.Equal("images.igdb.com", batch.Covers["example"].Host);

        void Reply(string host, string body)
        {
            var query = Message.Receive(worker.Input);
            Assert.Equal("network", query.Method);
            Assert.Equal(host, new Uri(query.Get<WebRequest>().Url).Host);
            Message.Send(worker.Output, "ok", new WebResponse(200, [], System.Text.Encoding.UTF8.GetBytes(body), "application/json"));
        }
    }

    [Fact]
    public void CollectionRunsInAnotherProcess()
    {
        using var worker = WorkerProcess.Start("fixture.worker");
        Assert.NotEqual(Environment.ProcessId, worker.Id);
        using var timer = new Timer(_ => worker.Stop(), null, 12000, Timeout.Infinite);
        var file = Path.Combine(AppContext.BaseDirectory, "fixture", "Example.dll");
        Message.Send(worker.Output, "load", new PackageData("org.daunloader.example", "Example.dll",
            new() { ["Example.dll"] = File.ReadAllBytes(file) }, []));
        var info = Message.Receive(worker.Input).Get<Description>();
        Assert.Equal("collection", info.Kind);
        Message.Send(worker.Output, "collection", null);
        Assert.Equal("ok", Message.Receive(worker.Input).Method);
    }
}
