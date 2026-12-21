using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class PackageTests
{
    private static byte[] Archive(string name)
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var output = zip.CreateEntry(name).Open();
            output.Write("hello!"u8);
        }

        return data.ToArray();
    }

    private static DownloadJob Save(string directory, string name, byte[] bytes)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, bytes);
        return new DownloadJob(Guid.NewGuid().ToString("N"), "package", path, JobState.Completed, bytes.Length,
            bytes.Length, Sha256: Convert.ToHexString(SHA256.HashData(bytes)));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("/outside")]
    [InlineData("nested/../../escape")]
    [InlineData("sub/..\\escape")]
    [InlineData("readme.txt:stream")]
    [InlineData("con.txt")]
    public void UnsafeArchiveLeavesNoOutput(string name)
    {
        using var temp = new TestDirectory();
        var job = Save(temp.Paths.Root, "sample.zip", Archive(name));
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([job], temp.Paths.Root, CancellationToken.None));
        Assert.Single(Directory.GetFileSystemEntries(temp.Paths.Root));
    }

    [Fact]
    public async Task SplitZipNeedsOrderedMatchingPartsAndKeepsExtractedFilesAfterCleanup()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var bytes = Archive("folder/file.txt");
        var first = Save(temp.Paths.Root, "example.zip.001", bytes[..30]);
        var second = Save(temp.Paths.Root, "example.zip.002", bytes[30..]);
        Assert.False(ArchiveExtractor.CanExtract([second, first]));
        Assert.False(ArchiveExtractor.CanExtract([first, second with { PackageId = "other" }]));
        Assert.False(ArchiveExtractor.CanExtract([first, second with { Sha256 = null }]));
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([first, second with { Sha256 = "bad" }],
            temp.Paths.Root, CancellationToken.None));
        var token = TestContext.Current.CancellationToken;
        var target = ArchiveExtractor.Extract([first, second], temp.Paths.Root, token);
        Assert.Throws<IOException>(() => ArchiveExtractor.Extract([first, second], temp.Paths.Root, token));
        Assert.True(File.Exists(first.FilePath) && File.Exists(second.FilePath));
        store.SaveJobs([first, second]);
        using var queue = new DownloadScheduler(store, 1);
        queue.RecordExtraction([first, second], target);
        Assert.All(store.Jobs(), job => Assert.Equal(target, job.ExtractedTo));
        await queue.RemoveAsync(new HashSet<string> { first.Id, second.Id }, true, token);
        Assert.Equal(2, store.Jobs().Count);
        Assert.All(store.Jobs(), file =>
        {
            Assert.True(file.ArchiveRemoved);
            Assert.Equal("Extracted", file.Status);
            Assert.Equal(target, file.ExtractedTo);
        });
        await queue.RemoveAsync(new HashSet<string> { first.Id, second.Id }, false, token);
        Assert.Empty(store.Jobs());
        Assert.False(File.Exists(first.FilePath) || File.Exists(second.FilePath));
        Assert.Equal("hello!", File.ReadAllText(Path.Combine(target, "folder/file.txt")));
    }

    [Fact]
    public async Task HistoryRemovalKeepsFilesAndChangedContentBlocksDeletion()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var file = Save(temp.Paths.Root, "keep.zip", Archive("data.txt"));
        store.Save(file);
        using var queue = new DownloadScheduler(store, 1);
        var ids = new HashSet<string> { file.Id };
        File.WriteAllBytes(file.FilePath, new byte[file.BytesReceived]);
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<IOException>(() => queue.RemoveAsync(ids, true, token));
        await queue.RemoveAsync(ids, false, token);
        Assert.Empty(queue.Snapshot());
        Assert.Empty(store.Jobs());
        Assert.True(File.Exists(file.FilePath));
    }

    [Fact]
    public async Task BulkRemovalKeepsExtractedHistoryOtherFilesAndUnselectedRows()
    {
        using var temp = new TestDirectory();
        var root = temp.Paths.Root;
        var store = new SqliteStateStore(temp.Paths);
        var parts = Enumerable.Range(1, 130).Select(i => Save(root, $"pack.part{i}.rar", [(byte)i])).ToArray();
        parts[0] = parts[0] with { ExtractedTo = root };
        var unrelated = Save(root, "unrelated.bin", [1]);
        var partial = Save(root, "occupied.bin", [2]) with { State = JobState.Paused };
        var staging = Path.Combine(root, $".{partial.Id}.part");
        File.WriteAllBytes(staging, [3]);
        store.SaveJobs([.. parts, partial, unrelated]);
        using var queue = new DownloadScheduler(store, 2);
        var ids = parts.Append(partial).Select(j => j.Id).ToHashSet();
        await queue.RemoveAsync(ids, true, TestContext.Current.CancellationToken);

        Assert.Equal([parts[0].Id, unrelated.Id], queue.Current.Select(j => j.Id));
        Assert.True(queue.Current[0].ArchiveRemoved);
        Assert.Equal(queue.Current, new SqliteStateStore(temp.Paths).Jobs());
        Assert.All(parts, part => Assert.False(File.Exists(part.FilePath)));
        Assert.False(File.Exists(staging));
        Assert.True(File.Exists(partial.FilePath));
        Assert.True(File.Exists(unrelated.FilePath));
    }

    [Fact]
    public async Task BulkRemovalChecksContentsBeforeDeletingEvenWhenDatesAndSizesMatch()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var first = Save(temp.Paths.Root, "one.bin", [1]);
        var second = Save(temp.Paths.Root, "two.bin", [2]);
        var saved = File.GetLastWriteTimeUtc(second.FilePath);
        store.SaveJobs([first, second with { CheckedWriteTicks = saved.Ticks }]);
        using var queue = new DownloadScheduler(store, 2);
        var ids = queue.Current.Select(j => j.Id).ToHashSet();
        File.WriteAllBytes(second.FilePath, [9]);
        File.SetLastWriteTimeUtc(second.FilePath, saved);
        await Assert.ThrowsAsync<IOException>(() => queue.RemoveAsync(ids, true, TestContext.Current.CancellationToken));
        Assert.Equal(2, store.Jobs().Count);
        Assert.True(File.Exists(first.FilePath));
        Assert.Equal(9, File.ReadAllBytes(second.FilePath)[0]);
    }

    [Fact]
    public async Task LockedFileKeepsItsRowAndEarlierRemovalsStayCommitted()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var first = Save(temp.Paths.Root, "one.bin", [1]);
        var second = Save(temp.Paths.Root, "two.bin", [2]);
        store.SaveJobs([first, second]);
        using var queue = new DownloadScheduler(store, 2);
        using var held = File.OpenRead(second.FilePath);
        var ids = queue.Current.Select(j => j.Id).ToHashSet();
        await Assert.ThrowsAsync<IOException>(() => queue.RemoveAsync(ids, true, TestContext.Current.CancellationToken));
        Assert.Equal(second, Assert.Single(queue.Current));
        Assert.Equal(second, Assert.Single(store.Jobs()));
        Assert.False(File.Exists(first.FilePath));
        Assert.True(File.Exists(second.FilePath));
    }

    [Fact]
    public async Task PackageChecksumsAndRecoveryArePerFile()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        using var queue = new DownloadScheduler(store, 2, new ArchiveHandler());
        var url = new Uri("https://example.invalid/book.bin");
        var digest = Convert.ToHexString(SHA256.HashData("abcdef"u8));
        queue.AddPackage([new(url, digest), new(url, new string('0', 64))], temp.Paths.Root, "Book");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (queue.Snapshot().Any(j => j.Pending))
        {
            await Task.Delay(30, deadline.Token);
        }

        var jobs = store.Jobs();
        Assert.Equal(jobs[0].PackageId, jobs[1].PackageId);
        Assert.Equal("Book", jobs[0].PackageName);
        Assert.True(File.Exists(jobs[0].FilePath));
        Assert.Equal(JobState.Failed, jobs[1].State);
        Assert.Contains("SHA-256", jobs[1].Error);
        Assert.False(File.Exists(jobs[1].FilePath));
    }

    [Fact]
    public async Task FolderRulesDetectDuplicatesAndKeepIsPersistent()
    {
        using var temp = new TestDirectory();
        var root = temp.Paths.Root;
        var url = new Uri("https://example.invalid/book.zip");
        Assert.Equal(Path.Combine(root, "Archives"), DownloadFiles.Destination(root, url, 2));
        Assert.Equal(Path.Combine(root, "book files"), DownloadFiles.Destination(root, url, 1));
        Assert.True(DownloadFiles.HasDuplicates([new(url), new(url)], [], root));
        var file = Save(root, "book.zip", Archive("text.txt"));
        Assert.True(DownloadFiles.HasDuplicates([new(url)], [], root));
        var store = new SqliteStateStore(temp.Paths);
        store.Save(file);
        using var queue = new DownloadScheduler(store, 1);
        var token = TestContext.Current.CancellationToken;
        queue.RecordExtraction([file], ArchiveExtractor.Extract([file], root, token));
        queue.KeepArchives(queue.Snapshot());
        Assert.True(Assert.Single(store.Jobs()).ArchiveKept);
        Assert.True(await DownloadFiles.MatchesAsync(file, token));
        File.WriteAllBytes(file.FilePath, new byte[file.BytesReceived]);
        Assert.False(await DownloadFiles.MatchesAsync(file, token));
    }

    [Fact]
    public async Task RefreshTracksChangesMissingAndRestoredFilesAcrossRestart()
    {
        using var temp = new TestDirectory();
        var bytes = "hello"u8.ToArray();
        var file = Save(temp.Paths.Root, "note.txt", bytes);
        var store = new SqliteStateStore(temp.Paths);
        store.Save(file);
        using var queue = new DownloadScheduler(store, 1);
        var token = TestContext.Current.CancellationToken;
        await queue.RefreshFilesAsync(queue.Current, false, token);
        var old = queue.Current;
        File.WriteAllBytes(file.FilePath, "world"u8.ToArray());
        File.SetLastWriteTimeUtc(file.FilePath, DateTime.UtcNow.AddSeconds(4));
        await queue.RefreshFilesAsync(queue.Current, false, token);
        Assert.Equal("Changed", Assert.Single(store.Jobs()).Status);
        File.Delete(file.FilePath);
        await queue.RefreshFilesAsync(queue.Current, true, token);
        var missing = Assert.Single(store.Jobs());
        Assert.Equal("Missing", missing.Status);
        Assert.Equal(0, missing.Progress);
        Assert.Equal(bytes.Length, missing.BytesReceived);
        File.WriteAllBytes(file.FilePath, bytes);
        await queue.RefreshFilesAsync(old, true, token);
        Assert.Equal("Missing", Assert.Single(queue.Current).Status);
        await queue.RefreshFilesAsync(queue.Current, false, token);
        Assert.Equal("Completed", Assert.Single(store.Jobs()).Status);
    }

    [Fact]
    public async Task IntentionalArchiveRemovalNeverClaimsAReplacementFile()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var file = Save(temp.Paths.Root, "sample.zip", Archive("text.txt"));
        store.Save(file);
        using var queue = new DownloadScheduler(store, 1);
        var token = TestContext.Current.CancellationToken;
        var output = ArchiveExtractor.Extract([file], temp.Paths.Root, token);
        queue.RecordExtraction([file], output);
        var ids = new HashSet<string> { file.Id };
        await queue.RemoveAsync(ids, true, token);
        File.WriteAllText(file.FilePath, "other");
        await queue.RefreshFilesAsync(queue.Current, true, token);
        Assert.Equal("Extracted", queue.Current[0].Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.RemoveAsync(ids, true, token));
        Directory.Move(output, output + "-moved");
        await queue.RefreshFilesAsync(queue.Current, false, token);
        Assert.Equal("Missing", queue.Current[0].Status);
        Assert.Equal("other", File.ReadAllText(file.FilePath));
    }

    [Fact]
    public async Task SourceFilesResolveOnStartWithStableNamesAndVerifyBeforePublishing()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var digest = Convert.ToHexString(SHA256.HashData("abcdef"u8));
        var page = new Uri("https://example.invalid/item");
        var handler = new MirrorHandler();
        var log = new RecoveryLog(temp.Paths);
        var count = 0;
        using var queue = new DownloadScheduler(store, 1, handler, resolve: (id, url, _) =>
        {
            Assert.Equal("fixture.source", id);
            Assert.Equal(page.Host, url.Host);
            Interlocked.Increment(ref count);
            return Task.FromResult(new Uri($"https://cdn.example.invalid{url.AbsolutePath}?temporary=true"));
        }, log: log);
        Assert.Throws<ArgumentException>(() => queue.AddPackage([new(page, FileName: "../test.zip")], temp.Paths.Root, "Test", "fixture.source"));
        queue.AddPackage([new(page, digest, "sample.part01.rar"),
            new(new Uri(page, "part2"), new string('0', 64), "sample.part02.rar"),
            new(new Uri(page, "blocked"), null, "optional.bin")], temp.Paths.Root, "Test", "fixture.source");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (queue.Snapshot().Any(j => j.Pending)) await Task.Delay(25, stop.Token);
        var jobs = new SqliteStateStore(temp.Paths).Jobs();
        Assert.Equal(3, count);
        Assert.Single(jobs.Select(j => j.PackageId).Distinct());
        Assert.Equal("sample.part01.rar", jobs[0].Name);
        Assert.Equal(digest, jobs[0].Sha256);
        Assert.Null(jobs[0].Source);
        Assert.True(File.Exists(jobs[0].FilePath));
        Assert.Contains("SHA-256", jobs[1].Error);
        Assert.Equal("fixture.source", jobs[1].SourcePlugin);
        Assert.Equal(new Uri(page, "part2"), jobs[1].Source);
        Assert.Contains("direct file", jobs[2].Error);
        var output = File.ReadAllText(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Contains("Verifying checksum", output);
        Assert.Contains("bytes=6/6", output);
        Assert.Contains("Checking response", output);
        Assert.Contains("FileResponse", output);
        Assert.Contains("http=200 type=binary content_length=6", output);
        Assert.Contains("http=200 type=html", output);
        Assert.DoesNotContain("temporary", output);
        Assert.DoesNotContain("example.invalid", output);
        Assert.False(File.Exists(jobs[1].FilePath) || File.Exists(jobs[2].FilePath));
    }

    private sealed class MirrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("cdn.example.invalid", request.RequestUri!.Host);
            var html = request.RequestUri.AbsolutePath == "/blocked";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html ? "<html>Blocked</html>" : "abcdef", System.Text.Encoding.UTF8,
                    html ? "text/html" : "application/octet-stream")
            });
        }
    }

    private sealed class ArchiveHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("abcdef") });
    }
}
