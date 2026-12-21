using System.Diagnostics;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class PrivacyTests
{
    [Fact]
    public void ClearingOldEventsKeepsRecentLinesInBothFilesAndLeavesOtherDataAlone()
    {
        using var temp = new TestDirectory();
        var log = new RecoveryLog(temp.Paths);
        Directory.CreateDirectory(log.DirectoryPath);
        var file = Path.Combine(log.DirectoryPath, "events.log");
        File.WriteAllText(file + ".other", "keep");
        foreach (var path in new[] { file, file + ".1" })
            File.WriteAllLines(path, [$"{DateTimeOffset.UtcNow.AddDays(-8):O} old", $"{DateTimeOffset.UtcNow.AddDays(-6):O} recent"]);
        log.Record(LogEvent.Started);
        foreach (var path in new[] { file, file + ".1" })
        {
            Assert.Contains("recent", File.ReadAllText(path));
            Assert.DoesNotContain("old", File.ReadAllText(path));
        }
        log.Clear();
        Assert.Equal(file + ".other", Assert.Single(Directory.GetFiles(log.DirectoryPath)));
        log.Record(LogEvent.Closed);
        Assert.Contains("Closed", File.ReadAllText(file));
    }

    [Fact]
    public async Task OnlyEmbeddedProfilesAreCleared()
    {
        using var temp = new TestDirectory();
        foreach (var name in new[] { "Browser", "SiteVerification", "Updates" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(temp.Paths.Cache, name));
            File.WriteAllText(Path.Combine(folder.FullName, "item"), "fixture");
        }
        Assert.True(await BrowserData.ClearAfterCloseAsync(temp.Paths));
        Assert.Equal("Updates", Path.GetFileName(Assert.Single(Directory.GetDirectories(temp.Paths.Cache))));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(500)]
    [InlineData(1000)]
    public void RecoverAndClearLargeQueuesWithoutRemovingPartialGroupsOrFiles(int count)
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var file = Path.Combine(temp.Paths.Root, "finished.txt");
        File.WriteAllText(file, "keep");
        var jobs = Enumerable.Range(0, count).Select(i => new DownloadJob($"job{i}", $"group{i / 2}",
            i == 0 ? file : $"test{i}", i % 4 == 3 ? JobState.Active : JobState.Completed, 1, 1)).ToArray();
        store.SaveJobs(jobs);
        var timer = Stopwatch.StartNew();
        using var queue = new DownloadScheduler(store, 1);
        var recovery = timer.ElapsedMilliseconds;
        Assert.Equal(count / 4, queue.InterruptedCount);
        var snapshot = queue.Current;
        timer.Restart();
        for (var i = 0; i < 1000; i++) Assert.Same(snapshot, queue.Current);
        var idle = timer.ElapsedMilliseconds;
        timer.Restart();
        Assert.Equal(count / 2, queue.ClearCompletedHistory(jobs.Select(j => j.Id).ToHashSet()));
        TestContext.Current.TestOutputHelper?.WriteLine($"jobs={count} recover={recovery}ms idle_reads={idle}ms clear={timer.ElapsedMilliseconds}ms");
        Assert.Equal(count / 2, store.Jobs().Count);
        Assert.Equal(count / 4, queue.Current.Count(j => j.State == JobState.Paused));
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public async Task UnavailableDestinationCanReturnWithoutLosingHistoryOrChecksum()
    {
        using var temp = new TestDirectory();
        var directory = Path.Combine(temp.Paths.Root, "volume");
        var file = Path.Combine(directory, "saved.txt");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("hello"u8));
        var original = new DownloadJob("entry", "group", file, JobState.Completed, 5, 5, Sha256: digest);
        var store = new SqliteStateStore(temp.Paths);
        store.Save(original);
        using var queue = new DownloadScheduler(store, 1);
        var token = TestContext.Current.CancellationToken;
        await queue.RefreshFilesAsync(queue.Current, true, token);
        Assert.Equal(FileCondition.Missing, Assert.Single(store.Jobs()).Condition);
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "hello");
        await queue.RefreshFilesAsync(queue.Current, true, token);
        var restored = Assert.Single(store.Jobs());
        Assert.Equal(FileCondition.Original, restored.Condition);
        Assert.Equal(digest, restored.Sha256);
        Assert.Equal(JobState.Completed, restored.State);
    }
}
