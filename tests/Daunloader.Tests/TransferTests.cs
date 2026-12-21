using System.Net;
using System.Net.Sockets;
using System.Text;
using Daunloader.Core;
using Daunloader.Hosting;
using Daunloader.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Daunloader.Tests;

public sealed class TransferTests
{
    [Fact]
    public void LegacyLinksAreProtectedAndBoundToTheOriginalDownload()
    {
        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        var url = new Uri("https://example.org/file?token=local-only-test");
        state.Save(new DownloadJob("job", "group", "file", JobState.Paused, 0, 8, url));
        Assert.DoesNotContain("local-only-test", Encoding.UTF8.GetString(File.ReadAllBytes(temp.Paths.Database)));
        using (var db = new SqliteConnection($"Data Source={temp.Paths.Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE jobs SET source=$url";
            command.Parameters.AddWithValue("$url", url.AbsoluteUri);
            command.ExecuteNonQuery();
        }
        var restored = new SqliteStateStore(temp.Paths);
        Assert.Equal(url, Assert.Single(restored.Jobs()).Source);
        Assert.DoesNotContain("local-only-test", Encoding.UTF8.GetString(File.ReadAllBytes(temp.Paths.Database)));
        var protector = new SourceProtection(temp.Paths);
        Assert.Null(protector.Read("other", protector.Protect("job", url)!));
    }

    [Fact]
    public async Task HttpsOnlyRejectsPlainLinksAndDowngradesAreAlwaysBlocked()
    {
        using var temp = new TestDirectory();
        using var handler = new RedirectHandler();
        using var queue = new DownloadScheduler(new SqliteStateStore(temp.Paths), 1, handler);
        queue.Configure(new Preferences(HttpsOnly: true));
        Assert.Throws<ArgumentException>(() => queue.Add(new Uri("http://example.org/test"), temp.Paths.Root));
        Assert.Empty(queue.Current);
        queue.Configure(new Preferences());
        queue.Add(new Uri("https://example.org/test"), temp.Paths.Root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await UntilAsync(() => queue.Current[0].State == JobState.Failed, deadline.Token);
        Assert.Contains("unsafe", queue.Current[0].Error);
        Assert.Equal(1, handler.Count);
    }

    private sealed class RedirectHandler : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("http://example.org/test") }
            });
        }
    }

    [Theory]
    [InlineData("206 Partial Content", "Content-Range: bytes 3-5/6\r\nETag: \"a\"\r\n", "def", "abcdef")]
    [InlineData("200 OK", "ETag: \"b\"\r\n", "new", "new")]
    [InlineData("206 Partial Content", "Content-Range: bytes 1-3/6\r\nETag: \"a\"\r\n", "def", null)]
    public async Task ResumeAfterRestartChecksServerRangeAndValidator(string status, string headers, string body, string? expected)
    {
        using var temp = new TestDirectory();
        var storage = new SqliteStateStore(temp.Paths);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var url = new Uri($"http://{server.LocalEndpoint}/readme.txt?test=1");
        using (var queue = new DownloadScheduler(storage, 1))
        {
            queue.Add(url, temp.Paths.Root);
            using var peer = await server.AcceptTcpClientAsync(token);
            Assert.Contains("GET /readme.txt?test=1", await HeadersAsync(peer, token));
            await peer.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 6\r\nETag: \"a\"\r\n\r\nab"u8.ToArray(), token);
            // Start the checkpoint interval only once the worker has received the headers.
            // On a busy host the response can sit in the socket while SQLite is still opening.
            await UntilAsync(() => queue.Snapshot()[0].EntityTag == "\"a\"", token);
            await Task.Delay(650, token);
            await peer.GetStream().WriteAsync("c"u8.ToArray(), token);
            await UntilAsync(() => queue.Snapshot()[0].BytesReceived == 3, token);
            queue.Add(url, temp.Paths.Root);
            Assert.Equal(JobState.Queued, queue.Snapshot()[1].State);
            queue.Toggle(queue.Snapshot()[1].Id);
            queue.PauseAll();
        }

        using var reopened = new DownloadScheduler(new SqliteStateStore(temp.Paths), 1);
        Assert.All(reopened.Snapshot(), row => Assert.Equal(JobState.Paused, row.State));
        var job = reopened.Snapshot()[0];
        Assert.Equal(3, job.BytesReceived);
        Assert.False(File.Exists(job.FilePath));
        reopened.Toggle(job.Id);
        using var resume = await server.AcceptTcpClientAsync(token);
        var request = await HeadersAsync(resume, token);
        Assert.Contains("Range: bytes=3-", request);
        Assert.Contains("If-Range: \"a\"", request);
        var reply = $"HTTP/1.1 {status}\r\n{headers}Content-Length: 3\r\n\r\n{body}";
        await resume.GetStream().WriteAsync(Encoding.ASCII.GetBytes(reply), token);
        await UntilAsync(() => !reopened.Snapshot()[0].Pending, token);
        var finished = storage.Jobs()[0];
        if (expected == null)
        {
            Assert.Equal(JobState.Failed, finished.State);
            Assert.False(File.Exists(job.FilePath));
        }
        else
        {
            Assert.Equal(JobState.Completed, finished.State);
            Assert.Equal(expected, File.ReadAllText(job.FilePath));
            Assert.Empty(Directory.GetFiles(temp.Paths.Root, "*.part"));
        }
    }

    [Fact]
    public async Task FailedRequestCanRetryWithoutOverwritingAnExistingFile()
    {
        using var temp = new TestDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var original = Path.Combine(temp.Paths.Root, "data.txt");
        File.WriteAllText(original, "original");
        using var queue = new DownloadScheduler(new SqliteStateStore(temp.Paths), 1, new RetryHandler());
        var url = new Uri("https://example.invalid/data.txt");
        queue.Add(url, temp.Paths.Root);
        await UntilAsync(() => queue.Snapshot()[0].State == JobState.Failed, deadline.Token);
        Assert.Contains("503", queue.Snapshot()[0].Error);
        queue.Toggle(queue.Snapshot()[0].Id);
        await UntilAsync(() => queue.Snapshot()[0].State == JobState.Completed, deadline.Token);
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Equal("retried", File.ReadAllText(Path.Combine(temp.Paths.Root, "data (1).txt")));
        Assert.False(DownloadScheduler.IsDirectLink(new Uri("https://me:pass@example.invalid/test")));
        Assert.False(DownloadScheduler.IsDirectLink(new Uri("file:///test")));
        Assert.Equal("download.bin", DownloadScheduler.SuggestedName(new Uri(url, "..%2Fbad")));
        Assert.Equal("download.bin", DownloadScheduler.SuggestedName(new Uri(url, "nul.exe")));
    }

    [Fact]
    public void SchemaUpgradeKeepsOldJobsAndPluginsAndPausesInterruptedJobs()
    {
        using var temp = new TestDirectory();
        using (var db = new SqliteConnection($"Data Source={temp.Paths.Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE jobs (id, package_id, path, state, received, total);
                CREATE TABLE plugins (id, version, enabled, manual);
                INSERT INTO jobs VALUES ('id', 'pkg', 'old.bin', 'Active', 12, 34);
                INSERT INTO plugins VALUES ('test', '1.0', 1, 0);
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        var store = new SqliteStateStore(temp.Paths);
        using var queue = new DownloadScheduler(store, 2);
        Assert.Equal(new DownloadJob("id", "pkg", "old.bin", JobState.Paused, 12, 34), Assert.Single(store.Jobs()));
        Assert.True(Assert.Single(store.Plugins()).Enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalCheckpointRecoversOnEitherSideOfRenameWithoutDownloadingAgain(bool moved)
    {
        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(temp.Paths.Root, "file.bin");
        var bytes = "payload"u8.ToArray();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        File.WriteAllBytes(moved ? path : Path.Combine(temp.Paths.Root, $".{id}.part"), bytes);
        state.Save(new DownloadJob(id, id, path, JobState.Active, bytes.Length, bytes.Length,
            new Uri("https://example.invalid/file.bin"), Sha256: hash));
        using var queue = new DownloadScheduler(state, 1, new RetryHandler());
        Assert.Equal(1, queue.InterruptedCount);
        Assert.Equal(JobState.Paused, queue.Current[0].State);
        Assert.Same(queue.Current, queue.Current);
        queue.Toggle(id);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await UntilAsync(() => !queue.Current[0].Pending, deadline.Token);
        Assert.Equal(JobState.Completed, queue.Current[0].State);
        Assert.Null(queue.Current[0].Source);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void PendingUpdateDetectsPartialUpgradeOnceAndDoesNotLaunchAnything()
    {
        using var temp = new TestDirectory();
        var log = new RecoveryLog(temp.Paths);
        log.Stage(new Version(0, 12, 0));
        Assert.True(log.CheckUpgrade(new Version(0, 11, 0)));
        Assert.False(log.CheckUpgrade(new Version(0, 11, 0)));
        log.Stage(new Version(0, 12, 0));
        Assert.False(log.CheckUpgrade(new Version(0, 12, 0)));
        var output = File.ReadAllText(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Contains("UpdateFailed", output);
        Assert.Contains("Updated", output);
        log.Record(LogEvent.Started, new DownloadJob("id", "id", Path.Combine(temp.Paths.Root, "sample.zip"),
            JobState.Active, 0, 4, new Uri("https://example.invalid/private?token=secret")));
        output = File.ReadAllText(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Contains("sample.zip", output);
        Assert.DoesNotContain("example.invalid", output);
        Assert.DoesNotContain("secret", output);
        Assert.DoesNotContain(temp.Paths.Root, output);
    }

    [Fact]
    public async Task BandwidthBudgetIsSharedAndCancellationInterruptsWaiting()
    {
        using var temp = new TestDirectory();
        using var queue = new DownloadScheduler(new SqliteStateStore(temp.Paths), 2, new BufferHandler());
        queue.Configure(new Preferences(MaxTransfers: 2, SpeedIndex: 1));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        queue.Add(new Uri("https://example.invalid/a.bin"), temp.Paths.Root);
        queue.Add(new Uri("https://example.invalid/b.bin"), temp.Paths.Root);
        await UntilAsync(() => queue.Current.All(j => j.State == JobState.Completed), deadline.Token);
        Assert.True(watch.ElapsedMilliseconds >= 1750);
        queue.Add(new Uri("https://example.invalid/c.bin"), temp.Paths.Root);
        queue.PauseAll();
        Assert.Equal(JobState.Paused, queue.Current[2].State);
    }

    private sealed class BufferHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[131072]) });
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Time { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Time;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public async Task DeletingAQueuedBatchCancelsTheActivePartWithoutStartingItsSiblings()
    {
        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new WaitingHandler();
        using var queue = new DownloadScheduler(state, 1, handler);
        var items = Enumerable.Range(1, 20).Select(i => new DownloadItem(new Uri($"https://example.invalid/part{i}"))).ToArray();
        queue.AddPackage(items, temp.Paths.Root, "Batch");
        await handler.Started.Task.WaitAsync(deadline.Token);
        var ids = queue.Current.Select(j => j.Id).ToHashSet();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.RemoveAsync(ids, true, new CancellationToken(true)));
        Assert.Equal(JobState.Active, queue.Current[0].State);
        await queue.RemoveAsync(ids, true, deadline.Token);
        Assert.Equal(1, handler.Count);
        Assert.Empty(queue.Current);
        Assert.Empty(state.Jobs());
    }

    [Fact]
    public async Task ShutdownDrainsOneWorkerAndPersistsTheWholeWaitingPackage()
    {
        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        using var handler = new WaitingHandler();
        var items = Enumerable.Range(1, 100).Select(i => new DownloadItem(new Uri($"https://example.invalid/part{i}"))).ToArray();
        using (var queue = new DownloadScheduler(state, 1, handler))
        {
            queue.AddPackage(items, temp.Paths.Root, "Batch");
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            queue.PauseAll();
            Assert.All(queue.Current, job => Assert.Equal(JobState.Paused, job.State));
        }
        Assert.Equal(1, handler.Count);
        using var restored = new DownloadScheduler(state, 1);
        Assert.Equal(0, restored.InterruptedCount);
        Assert.Equal(100, restored.Current.Count);
        Assert.All(restored.Current, job => Assert.Equal(JobState.Paused, job.State));
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task OvernightWindowPersistsOrderAndRetriesOnlyWhenDue()
    {
        using var temp = new TestDirectory();
        var state = new SqliteStateStore(temp.Paths);
        var clock = new TestClock();
        var log = new RecoveryLog(temp.Paths);
        using var queue = new DownloadScheduler(state, 1, new RetryHandler(), clock, log: log);
        var policy = new Preferences(MaxTransfers: 1, Scheduled: true, RetryCount: 1);
        Assert.True(policy.AllowsHour(1));
        Assert.False(policy.AllowsHour(7));
        queue.Configure(policy);
        queue.Add(new Uri("https://example.invalid/one"), temp.Paths.Root);
        queue.Add(new Uri("https://example.invalid/two"), temp.Paths.Root);
        var initial = queue.Snapshot();
        queue.MovePackage(initial[1].Id, initial[0].Id);
        Assert.Equal("two", state.Jobs()[0].Name);
        Assert.All(queue.Snapshot(), j => Assert.Equal(JobState.Queued, j.State));
        clock.Time = clock.Time.AddHours(10);
        queue.Tick();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await UntilAsync(() => queue.Snapshot()[1].State == JobState.Completed, deadline.Token);
        Assert.Contains("Retry", queue.Snapshot()[0].Error);
        var retry = Assert.Single(File.ReadLines(Path.Combine(log.DirectoryPath, "events.log")), l => l.Contains("Retrying", StringComparison.Ordinal));
        Assert.Contains("http=503", retry);
        Assert.Contains("attempt=1 bytes=0/? retry_in=2s", retry);
        clock.Time = clock.Time.AddSeconds(3);
        queue.Tick();
        await UntilAsync(() => queue.Snapshot()[0].State == JobState.Completed, deadline.Token);
        Assert.Equal("two", state.Jobs()[0].Name);
    }

    [Fact]
    public async Task InsufficientSpaceFailsBeforeAnyPartialIsWritten()
    {
        using var temp = new TestDirectory();
        using var queue = new DownloadScheduler(new SqliteStateStore(temp.Paths), 1, new RetryHandler(), available: _ => 0);
        queue.Add(new Uri("https://example.invalid/file"), temp.Paths.Root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await UntilAsync(() => !queue.Snapshot()[0].Pending, deadline.Token);
        queue.Toggle(queue.Snapshot()[0].Id);
        await UntilAsync(() => !queue.Snapshot()[0].Pending, deadline.Token);
        Assert.Contains("free space", queue.Snapshot()[0].Error);
        Assert.Empty(Directory.GetFiles(temp.Paths.Root, "*.part"));
    }

    [Fact]
    public async Task TransferFailuresRecordSafeStagesAndReasonsWithoutUiPolling()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var log = new RecoveryLog(temp.Paths);
        const string privateText = "https://example.invalid/private?key=secret\nInjected";
        Exception[] causes = [
            new ResolutionException(ResolutionIssue.NoLink, 200),
            new ResolutionException(ResolutionIssue.BrowserRequired, 403),
            new ResolutionException(ResolutionIssue.Network, inner: new HttpRequestException(HttpRequestError.NameResolutionError, privateText)),
            new ResolutionException(ResolutionIssue.WorkerStopped),
            new IOException(privateText),
            new HttpRequestException(privateText, null, HttpStatusCode.TooManyRequests)
        ];
        var index = 0;
        using var queue = new DownloadScheduler(store, 1, new RetryHandler(),
            resolve: (_, _, _) => Task.FromException<Uri>(causes[index++]), log: log);
        // Each mirror fails independently. A challenge holds the rest of that mirror's parts.
        queue.AddPackage(Enumerable.Range(1, causes.Length).Select(n => new DownloadItem(
            new Uri($"https://{n}.example.invalid/file?key=secret"), FileName: $"sample.part{n}.rar"))
            .ToArray(), temp.Paths.Root, "Private listing", "fixture.plugin");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await UntilAsync(() => queue.Current.All(j => j.State == JobState.Failed), stop.Token);
        var failures = File.ReadLines(Path.Combine(log.DirectoryPath, "events.log"))
            .Where(l => l.Contains(" Failed ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(causes.Length, failures.Length);
        var jobs = store.Jobs();
        string[] reasons = ["no direct file", "browser interaction", "DNS", "process stopped", "IOException", "HTTP 429"];
        for (var i = 0; i < reasons.Length; i++)
        {
            var job = jobs[i];
            Assert.Contains(reasons[i], job.Error);
            var line = failures[i];
            Assert.Contains($"{job.Name} | Resolving file link - ", line);
            Assert.Contains(job.Error!, line);
            Assert.Contains($"plugin=fixture.plugin package={job.PackageId[..8]}", line);
            Assert.Contains("attempt=1 bytes=0/?", line);
        }
        var output = File.ReadAllText(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Contains("Resolver.BrowserRequired http=403", output);
        Assert.DoesNotContain("example.invalid", output);
        Assert.DoesNotContain("secret", output);
        Assert.DoesNotContain("Injected", output);
        Assert.DoesNotContain("Private listing", output);
        Assert.DoesNotContain(temp.Paths.Root, output);
    }

    private static async Task<string> HeadersAsync(TcpClient peer, CancellationToken token)
    {
        using var reader = new StreamReader(peer.GetStream(), leaveOpen: true);
        var lines = new StringBuilder();
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            lines.AppendLine(line);
        }

        return lines.ToString();
    }

    private static async Task UntilAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready())
        {
            await Task.Delay(15, token);
        }
    }

    private sealed class RetryHandler : HttpMessageHandler
    {
        private int requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(++requests == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("retried") });
    }
}
