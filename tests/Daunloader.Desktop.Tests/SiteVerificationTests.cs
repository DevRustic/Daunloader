// Exercise the complete handoff with a local stand-in for the native browser.
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    private sealed class TestSite : ISiteView
    {
        public Control View { get; } = new Border { Child = new TextBlock { Text = "Offline site", Margin = new Avalonia.Thickness(20) } };
        public List<Uri> Pages { get; } = [];
        public bool Closed { get; private set; }
        public int Rejected { get; private set; }
        public event Action<BrowserFile>? Offered;
        public event Action<Uri, int, int>? NavigationFinished;
        public void FinishPage(Uri page, int status, int error) => NavigationFinished?.Invoke(page, status, error);
        public event Action? LeavePage;
        public event Action<string>? Problem;

        public Task OpenAsync(Uri page, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Pages.Add(page);
            return Task.CompletedTask;
        }

        public void ShowError() => Problem?.Invoke("Test error");
        public void TabOut() => LeavePage?.Invoke();
        public void Offer(string url, string name, Task? wait = null, bool clicked = true) =>
            Offered?.Invoke(new BrowserFile(new Uri(url), name, () => Rejected++, async (path, progress, token) =>
            {
                File.WriteAllText(path, "test");
                progress.Report(4);
                if (wait != null) await wait.WaitAsync(token).ConfigureAwait(false);
            }, clicked));

        public void Dispose() => Closed = true;
    }

    private DownloadJob Held(int part) => new(Guid.NewGuid().ToString("N"), "package", Path.Combine(Paths.Root, $"Demo.part{part}.zip"),
        JobState.Failed, 0, null, new Uri($"https://files.example.org/fixture/{part}"),
        Error: "Resolving file link - The file host requires browser interaction. (HTTP 403)",
        SourcePlugin: "org.example.fixture", PackageName: "Demo files");

    [AvaloniaTheory]
    [InlineData(BaseTheme.Dark)]
    [InlineData(BaseTheme.Light)]
    [InlineData(BaseTheme.PastelPink)]
    public void SiteVerificationAppearsOnceAndFiltersByPackageAndOrigin(BaseTheme theme)
    {
        var state = new SqliteStateStore(Paths);
        var files = new[] { Held(1), Held(2) };
        foreach (var file in files) state.Save(file);
        var model = new ShellViewModel(state, new JsonPreferences(Paths), enableTransfers: true);
        var window = new MainWindow(model) { Width = 830, Height = 580 };
        window.Show();
        model.ThemeIndex = (int)theme;
        model.Navigate(Page.Downloads);
        Assert.Equal("Open site", Assert.Single(model.Rows).Status);
        Assert.Contains("files.example.org", model.VerificationNotice);
        Assert.Single(ShellViewModel.DownloadNotifications([], files));
        Assert.Empty(ShellViewModel.DownloadNotifications(files, [files[0] with { State = JobState.Completed }, files[1]]));
        Assert.Equal(files, ShellViewModel.VerificationFiles([.. files, Held(3) with { PackageId = "other" },
            Held(4) with { Source = new Uri("https://elsewhere.example.org/") }]));
        CaptureMenu(window, $"site-verification-{theme}");
        var button = window.FindControl<Button>("VerifySite")!;
        Assert.True(button.Focus());
        Press(window, PhysicalKey.Enter);
        Assert.Empty(window.OwnedWindows);
        Assert.Contains("Enable", model.Feedback);
        model.Filter(JobState.Completed);
        Assert.Null(model.VerificationNotice);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SiteVerificationTracksTheWholePackageFromTheFirstClick()
    {
        var state = new SqliteStateStore(Paths);
        var files = Enumerable.Range(1, 18).Select(Held).ToArray();
        foreach (var file in files) state.Save(file);
        using var queue = new DownloadScheduler(state, 3);
        using var browser = new TestSite();
        var log = new RecoveryLog(Paths);
        var window = new VerificationDialog(files, browser, _ => Assert.Fail("Unexpected external navigation"),
            (job, offer, token) => queue.RunBrowserDownloadAsync(job.Id, offer.SaveAsync, token),
            () => queue.AvailableBrowserSlots, _ => true, log);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(files[0].Source, Assert.Single(browser.Pages));
        browser.FinishPage(files[0].Source!, 200, 0);
        browser.ShowError();
        Assert.Equal("Test error", window.FindControl<TextBlock>("Message")!.Text);
        browser.Offer("https://files.example.org.other.invalid/file", files[0].Name);
        browser.Offer("https://files.example.org/file", "other.zip");
        Assert.Equal(2, browser.Rejected);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string url = "https://cdn.files.example.org/test";
        browser.Offer(url, files[0].Name, release.Task);
        browser.Offer(url, files[0].Name);
        for (int i = 0; i < 100 && browser.Pages.Count < 2; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(3, browser.Rejected);
        var running = Assert.Single(queue.Current, j => j.State == JobState.Active);
        Assert.Equal(4, running.BytesReceived);
        Assert.False(File.Exists(files[0].FilePath));
        Assert.Equal(files[1].Source, browser.Pages[1]);
        browser.FinishPage(files[1].Source!, 0, 7);
        var pageLog = File.ReadAllText(Path.Combine(log.DirectoryPath, "events.log"));
        Assert.Contains($"{files[0].Name} | http=200 browser_error=0", pageLog);
        Assert.Contains($"{files[1].Name} | http=none browser_error=7", pageLog);
        Assert.DoesNotContain("https://", pageLog);
        Assert.False(window.FindControl<Button>("NextButton")!.IsVisible);
        CaptureMenu(window, "site-approval");
        foreach (var job in files.Skip(1)) browser.Offer(url, job.Name);
        release.SetResult();
        for (var i = 0; i < 450 && !browser.Closed; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(browser.Closed);
        Assert.Equal(3, browser.Rejected);
        Assert.All(queue.Current, j =>
        {
            Assert.Equal(JobState.Completed, j.State);
            Assert.Equal("test", File.ReadAllText(j.FilePath));
            Assert.NotNull(j.Sha256);
        });
        Assert.Empty(Directory.GetFiles(Paths.Root, "*.browser"));
    }

    [AvaloniaFact]
    public async Task SiteVerificationReturningToQueueKeepsTheTransferAlive()
    {
        var state = new SqliteStateStore(Paths);
        var first = Held(1);
        var second = Held(2);
        state.Save(first);
        state.Save(second);
        using var queue = new DownloadScheduler(state, 1);
        using var browser = new TestSite();
        var window = new VerificationDialog([first, second], browser, _ => Assert.Fail("Unexpected external navigation"),
            (job, offer, token) => queue.RunBrowserDownloadAsync(job.Id, offer.SaveAsync, token),
            () => queue.AvailableBrowserSlots, _ => true);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.Offer("https://files.example.org/test", first.Name, release.Task, clicked: false);
        Assert.Single(browser.Pages);
        Assert.True(window.FindControl<Button>("NextButton")!.Focus());
        Press(window, PhysicalKey.Enter);
        Assert.Equal(second.Source, browser.Pages[1]);
        browser.TabOut();
        Press(window, PhysicalKey.Enter);
        Assert.False(browser.Closed);
        Assert.Equal(WindowState.Minimized, window.WindowState);
        release.SetResult();
        for (var i = 0; i < 150 && !browser.Closed; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(browser.Closed);
        Assert.Equal(JobState.Completed, queue.Current.Single(j => j.Id == first.Id).State);
        Assert.True(DownloadScheduler.NeedsVerification(queue.Current.Single(j => j.Id == second.Id)));
    }

    [Theory]
    [InlineData("http://files.example.org/")]
    [InlineData("https://files.example.org:444/")]
    [InlineData("https://elsewhere.invalid/")]
    [InlineData("https://user@files.example.org/")]
    [InlineData("file:///example")]
    public void SiteVerificationRestrictsNavigation(string address) =>
        Assert.False(VerificationDialog.OnSite(Held(1).Source!, new Uri(address)));
}
