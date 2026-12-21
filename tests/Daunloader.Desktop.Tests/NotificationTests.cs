using Daunloader.Core;

namespace Daunloader.Desktop.Tests;

public sealed class NotificationTests
{
    [Fact]
    public void OneSummaryAfterTheLastPartIncludingMixedOutcomesAndRetry()
    {
        var parts = Enumerable.Range(1, 18).Select(i =>
            new DownloadJob($"part{i}", "bundle", $"sample.part{i}.rar", JobState.Active, 0, null, PackageName: "Example")).ToArray();
        var previous = parts.ToArray();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            parts[i] = parts[i] with { State = i == 0 ? JobState.Failed : JobState.Completed };
            Assert.Empty(ShellViewModel.DownloadNotifications(previous, parts));
            previous = parts.ToArray();
        }
        foreach (var state in new[] { JobState.Paused, JobState.Queued, JobState.Active })
        {
            parts[^1] = parts[^1] with { State = state };
            Assert.Empty(ShellViewModel.DownloadNotifications(previous, parts));
        }
        parts[^1] = parts[^1] with { State = JobState.Completed };
        Assert.Equal("Example · 1 of 18 files failed", Assert.Single(ShellViewModel.DownloadNotifications(previous, parts)));
        previous = parts.ToArray();
        Assert.Empty(ShellViewModel.DownloadNotifications(previous, parts));
        Assert.Empty(ShellViewModel.DownloadNotifications(previous, parts[1..]));
        parts[0] = parts[0] with { State = JobState.Completed };
        Assert.Equal("Example · 18 files completed", Assert.Single(ShellViewModel.DownloadNotifications(previous, parts)));
    }

    [Fact]
    public void IndependentListingsFinishingTogetherGetSeparateSummaries()
    {
        var a = new DownloadJob("a", "one", "first.zip", JobState.Completed, 10, 10);
        var b = a with { Id = "b", PackageId = "two", PackageName = "Collection", State = JobState.Failed };
        var c = b with { Id = "c" };
        Assert.Equal(["first.zip · Completed", "Collection · 2 of 2 files failed"],
            ShellViewModel.DownloadNotifications([], [a, b, c]));
        Assert.Empty(ShellViewModel.DownloadNotifications([a, b, c], [b, c, a]));
    }
}
