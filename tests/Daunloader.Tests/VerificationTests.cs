// Exercise a challenged package and user-selected browser output with offline files.
using System.Net;
using System.Security.Cryptography;
using Daunloader.Core;
using Daunloader.Hosting;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

public sealed class VerificationTests
{
    private const string LegacyError = "Resolving file link - The file host requires browser interaction. (HTTP 403)";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChallengeStopsOnlyThatMirrorInThatPackage(bool typed)
    {
        using var temp = new TestDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var store = new SqliteStateStore(temp.Paths);
        var log = new RecoveryLog(temp.Paths);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<Uri> Resolve(string plugin, Uri page, CancellationToken token)
        {
            if (page.Host != "first.invalid" || page.AbsolutePath == "/unrelated") return page;
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(token);
            if (typed) throw new PluginFailureException(PluginFailure.NeedsBrowser);
            throw new ResolutionException(ResolutionIssue.BrowserRequired, 403);
        }

        using var queue = new DownloadScheduler(store, 5, new LocalFile(), resolve: Resolve, log: log);
        var parts = Enumerable.Range(1, 18).Select(n => new DownloadItem(
            new Uri($"https://first.invalid/{n}"), FileName: $"demo.part{n}.rar"));
        queue.AddPackage([.. parts, new(new Uri("https://second.invalid/next"), FileName: "other.bin")],
            temp.Paths.Root, "Demo", "fixture");
        queue.AddPackage([new(new Uri("https://first.invalid/unrelated"), FileName: "separate.bin")],
            temp.Paths.Root, null, "fixture");

        while (Volatile.Read(ref calls) == 0 || queue.Current.Count(job => job.State == JobState.Completed) < 2)
            await Task.Delay(10, deadline.Token);
        Assert.Equal(1, Volatile.Read(ref calls));
        release.SetResult();
        while (queue.Current.Any(job => job.Pending)) await Task.Delay(10, deadline.Token);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(18, queue.Current.Count(DownloadScheduler.NeedsVerification));
        Assert.Equal(18, store.Jobs().Count(DownloadScheduler.NeedsVerification));
        Assert.Single(File.ReadLines(Path.Combine(log.DirectoryPath, "events.log")), line => line.Contains(" Failed ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEarlierTransferCanFinishButCannotRetryThroughAHeldMirror()
    {
        using var temp = new TestDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var queue = new DownloadScheduler(new SqliteStateStore(temp.Paths), 2, new LocalFile(response.Task),
            resolve: (_, page, _) => ++calls == 1 ? Task.FromResult(page)
                : throw new PluginFailureException(PluginFailure.NeedsBrowser));
        queue.Configure(new Preferences(MaxTransfers: 2, RetryCount: 3));
        queue.AddPackage([new(new Uri("https://first.invalid/1"), FileName: "first.zip"),
            new(new Uri("https://first.invalid/2"), FileName: "second.zip")], temp.Paths.Root, null, "fixture");
        while (!DownloadScheduler.NeedsVerification(queue.Current[1])) await Task.Delay(10, deadline.Token);
        Assert.Equal(JobState.Active, queue.Current[0].State);
        response.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        while (queue.Current[0].State == JobState.Active) await Task.Delay(10, deadline.Token);
        Assert.All(queue.Current, job => Assert.True(DownloadScheduler.NeedsVerification(job)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task BrowserCompletionVerifiesTheFileAndRetiresTheOriginalLink()
    {
        using var temp = new TestDirectory();
        var token = TestContext.Current.CancellationToken;
        var store = new SqliteStateStore(temp.Paths);
        var log = new RecoveryLog(temp.Paths);
        var bytes = "downloaded"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var job = Failed(temp) with { BytesReceived = 2, TotalBytes = bytes.Length, Sha256 = digest, EntityTag = "partial" };
        store.Save(job);
        using var queue = new DownloadScheduler(store, 1, new LocalFile(), log: log);
        Assert.True(DownloadScheduler.NeedsVerification(Assert.Single(queue.Current)));
        var partial = Path.Combine(temp.Paths.Root, $".{job.Id}.part");
        await File.WriteAllBytesAsync(partial, bytes[..2], token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = queue.RunBrowserDownloadAsync(job.Id, async (path, progress, cancellation) =>
        {
            progress.Report(5);
            progress.Report(3);
            await release.Task.WaitAsync(cancellation);
            await File.WriteAllBytesAsync(path, bytes, cancellation);
        }, token);
        var active = Assert.Single(queue.Current);
        Assert.Equal(JobState.Active, active.State);
        Assert.Equal(5, active.BytesReceived);
        // Incomplete browser data must never replace the previous resumable checkpoint.
        Assert.Equal(2, Assert.Single(store.Jobs()).BytesReceived);
        Assert.Equal(0, queue.AvailableBrowserSlots);
        release.SetResult();
        Assert.True(await download);
        Assert.Equal(1, queue.AvailableBrowserSlots);
        Assert.Empty(Directory.GetFiles(temp.Paths.Root, "*.browser"));
        Assert.False(File.Exists(partial));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(job.FilePath, token));
        var saved = Assert.Single(store.Jobs());
        Assert.Equal(JobState.Completed, saved.State);
        Assert.Null(saved.Error);
        Assert.Null(saved.Source);
        Assert.Null(saved.EntityTag);
        Assert.Equal(bytes.Length, saved.BytesReceived);
        Assert.Equal(bytes.Length, saved.TotalBytes);
        Assert.Equal(digest, saved.Sha256);
        Assert.NotNull(saved.Finished);
        Assert.False(DownloadScheduler.NeedsVerification(saved));
        var events = File.ReadAllLines(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Single(events, line => line.Contains(" BrowserDownloadStarted ", StringComparison.Ordinal));
        Assert.Single(events, line => line.Contains(" Completed ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MismatchesStaleRowsAndDestinationConflictsNeverOverwriteData()
    {
        using var temp = new TestDirectory();
        var token = TestContext.Current.CancellationToken;
        var store = new SqliteStateStore(temp.Paths);
        var log = new RecoveryLog(temp.Paths);
        var job = Failed(temp) with { Sha256 = Convert.ToHexString(SHA256.HashData("ok"u8)) };
        store.Save(job);
        using var queue = new DownloadScheduler(store, 1, new LocalFile(), log: log);

        Assert.False(await queue.RunBrowserDownloadAsync(job.Id, (p, _, ct) => File.WriteAllTextAsync(p, "bad", ct), token));
        Assert.False(await queue.RunBrowserDownloadAsync(job.Id, (p, _, ct) => File.WriteAllTextAsync(p, "", ct), token));
        Assert.False(await queue.RunBrowserDownloadAsync(job.Id, (_, _, _) => throw new IOException("private?token=hidden"), token));
        Assert.False(File.Exists(job.FilePath));
        Assert.False(await queue.RunBrowserDownloadAsync(job.Id, async (path, _, ct) =>
        {
            await File.WriteAllTextAsync(path, "ok", ct);
            await File.WriteAllTextAsync(job.FilePath, "keep", ct);
        }, token));
        Assert.Equal("keep", await File.ReadAllTextAsync(job.FilePath, token));
        Assert.True(DownloadScheduler.NeedsVerification(Assert.Single(queue.Current)));
        Assert.Empty(Directory.GetFiles(temp.Paths.Root, "*.browser"));

        var called = false;
        await queue.RemoveAsync(new HashSet<string> { job.Id }, false, token);
        Assert.False(await queue.RunBrowserDownloadAsync(job.Id, (_, _, _) => { called = true; return Task.CompletedTask; }, token));
        Assert.False(called);
        Assert.Empty(store.Jobs());
        var events = File.ReadAllText(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Contains("Browser.InvalidDataException", events);
        Assert.Contains("SHA-256 checksum", events);
        Assert.Contains("Browser.IOException", events);
        Assert.DoesNotContain("hidden", events);
        Assert.DoesNotContain(temp.Paths.Root, events);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("stop")]
    [InlineData("cancel")]
    [InlineData("remove")]
    public async Task BrowserCancellationCleansUpAndDoesNotCommitLateOutput(string action)
    {
        using var temp = new TestDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lifetime = new CancellationTokenSource();
        var store = new SqliteStateStore(temp.Paths);
        var job = Failed(temp);
        store.Save(job);
        var log = new RecoveryLog(temp.Paths);
        using var queue = new DownloadScheduler(store, 2, new LocalFile(), log: log);
        IProgress<long>? late = null;
        var worker = queue.RunBrowserDownloadAsync(job.Id, (path, progress, cancellation) =>
        {
            late = progress;
            File.WriteAllText(path, "partial");
            progress.Report(7);
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        }, lifetime.Token);
        Assert.Equal(JobState.Active, queue.Current[0].State);
        Assert.Equal(1, queue.AvailableBrowserSlots);
        var duplicate = false;
        Assert.False(await queue.RunBrowserDownloadAsync(job.Id, (_, _, _) =>
        {
            duplicate = true;
            return Task.CompletedTask;
        }, deadline.Token));
        Assert.False(duplicate);
        switch (action)
        {
            case "pause": queue.Toggle(job.Id); break;
            case "stop": await Task.Run(queue.PauseAll, deadline.Token).WaitAsync(deadline.Token); break;
            case "cancel": lifetime.Cancel(); break;
            case "remove": await queue.RemoveAsync(new HashSet<string> { job.Id }, false, deadline.Token); break;
        }
        Assert.False(await worker.WaitAsync(deadline.Token));
        Assert.Equal(2, queue.AvailableBrowserSlots);
        var cause = action switch { "cancel" => "caller", "stop" => "pause-all", _ => "queue" };
        Assert.Contains($"cause={cause} bytes=7", File.ReadAllText(Path.Combine(log.DirectoryPath, "events.log")));
        late!.Report(999);
        Assert.False(File.Exists(job.FilePath));
        Assert.Empty(Directory.GetFiles(temp.Paths.Root, "*.browser"));
        if (action == "remove")
        {
            Assert.Empty(queue.Current);
            Assert.Empty(store.Jobs());
        }
        else
        {
            Assert.Equal(job, Assert.Single(queue.Current));
            Assert.True(DownloadScheduler.NeedsVerification(Assert.Single(store.Jobs())));
            Assert.True(await queue.RunBrowserDownloadAsync(job.Id,
                (path, _, ct) => File.WriteAllTextAsync(path, "retry", ct), deadline.Token));
        }
    }

    [Fact]
    public async Task BrowserTransferSharesTheQueueLimitAndReleasesTheNextDownload()
    {
        using var temp = new TestDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var store = new SqliteStateStore(temp.Paths);
        var job = Failed(temp);
        store.Save(job);
        var next = Failed(temp) with { FilePath = Path.Combine(temp.Paths.Root, "second.zip") };
        store.Save(next);
        using var queue = new DownloadScheduler(store, 1, new LocalFile());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var browser = queue.RunBrowserDownloadAsync(job.Id, async (path, _, ct) =>
        {
            await release.Task.WaitAsync(ct);
            await File.WriteAllTextAsync(path, "value", ct);
        }, deadline.Token);
        queue.Add(new Uri("https://local.invalid/next.zip"), temp.Paths.Root);
        Assert.Equal(JobState.Queued, queue.Current[^1].State);
        var busy = false;
        Assert.False(await queue.RunBrowserDownloadAsync(next.Id, (_, _, _) =>
        {
            busy = true;
            return Task.CompletedTask;
        }, deadline.Token));
        Assert.False(busy);
        release.SetResult();
        Assert.True(await browser);
        while (queue.Current[^1].Pending) await Task.Delay(10, deadline.Token);
        Assert.Equal(JobState.Completed, queue.Current[^1].State);
        Assert.Equal(1, queue.AvailableBrowserSlots);
    }

    [Fact]
    public void OrdinaryRefusalsAndNonPluginLinksDoNotOfferVerification()
    {
        using var temp = new TestDirectory();
        var job = Failed(temp);
        Assert.True(DownloadScheduler.NeedsVerification(job));
        Assert.False(DownloadScheduler.NeedsVerification(job with { SourcePlugin = null }));
        Assert.False(DownloadScheduler.NeedsVerification(job with { Source = new Uri("http://first.invalid/") }));
        Assert.False(DownloadScheduler.NeedsVerification(job with { State = JobState.Paused }));
        Assert.False(DownloadScheduler.NeedsVerification(job with { Error = "Resolving file link - The host refused access (HTTP 403)." }));
    }

    private static DownloadJob Failed(TestDirectory temp) => new(Guid.NewGuid().ToString("N"), "demo",
        Path.Combine(temp.Paths.Root, "demo.zip"), JobState.Failed, 0, null,
        new Uri("https://first.invalid/1"), Error: LegacyError, SourcePlugin: "fixture");

    private sealed class LocalFile(Task<HttpResponseMessage>? response = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            response?.WaitAsync(cancellationToken) ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) });
    }
}
