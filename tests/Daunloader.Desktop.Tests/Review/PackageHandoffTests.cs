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
    [AvaloniaFact]
    public async Task SiteVerificationOpensAPreviousPackageWithSignedSourcePermissions()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var state = new SqliteStateStore(Paths);
        var feed = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var installer = new CatalogInstaller(feed, Paths, state);
        var source = feed.Catalog().Single(r => r.Id == "org.daunloader.fitgirl");
        foreach (var entry in installer.Plan([source])) installer.Install(entry, true);
        foreach (var part in Enumerable.Range(1, 18))
            state.Save(Held(part) with { SourcePlugin = source.Id, Source = new Uri($"https://fuckingfast.co/offline-{part}") });

        var model = new ShellViewModel(state, new JsonPreferences(Paths), feed, Paths, enableTransfers: true);
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        Assert.True(model.CanOpenSite(model.Jobs[0]));
        Assert.False(model.CanOpenSite(model.Jobs[0] with { Source = new Uri("https://elsewhere.invalid/") }));
        Assert.Contains("18 files", model.VerificationNotice);
        Assert.True(window.FindControl<Button>("VerifySite")!.Focus());
        Press(window, PhysicalKey.Enter);
        var dialog = Assert.IsType<VerificationDialog>(Assert.Single(window.OwnedWindows));
        Assert.Equal("1 of 18", dialog.FindControl<TextBlock>("PartNumber")!.Text);
        Assert.Equal("fuckingfast.co", dialog.FindControl<TextBlock>("Site")!.Text);
        Press(dialog, PhysicalKey.Escape);
        Assert.All(state.Jobs(), j => Assert.True(DownloadScheduler.NeedsVerification(j)));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = model.Jobs[0];
        var offer = new BrowserFile(first.Source!, first.Name, () => Assert.Fail("Unexpected rejection"),
            async (destination, progress, token) =>
            {
                progress.Report(4);
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                await File.WriteAllTextAsync(destination, "test", token).ConfigureAwait(false);
            });
        var transfer = model.RunBrowserDownloadAsync(first, offer, TestContext.Current.CancellationToken);
        Assert.Equal(1, model.Active);
        Assert.True(Assert.Single(model.Rows).Active);
        Assert.Contains("17 files", model.VerificationNotice);
        Assert.False(model.CanOpenSite(first));
        release.SetResult();
        Assert.True(await transfer);
        Assert.Equal(1, model.Completed);
        Assert.Equal("Open site", Assert.Single(model.Rows).Status);
        window.Close();
    }
}
