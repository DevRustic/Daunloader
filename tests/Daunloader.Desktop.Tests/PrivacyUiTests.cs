using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    [AvaloniaFact]
    public async Task PrivacyAndAboutWorkFromTheKeyboard()
    {
        var state = new SqliteStateStore(Paths);
        state.RememberSearch("Test game");
        state.Save(new DownloadJob("complete", "one", "saved.zip", JobState.Completed, 10, 10));
        state.Save(new DownloadJob("paused", "other", "partial.zip", JobState.Paused, 4, 10));
        var model = new ShellViewModel(state, new JsonPreferences(Paths), paths: Paths, enableTransfers: true);
        var window = new MainWindow(model) { Width = 830, Height = 550 };
        window.Show();
        model.Navigate(Page.Settings);
        window.SetRenderScaling(1.5);
        Assert.True(window.FindControl<CheckBox>("RecognizeClipboard")!.IsEffectivelyVisible);
        Assert.True(window.FindControl<CheckBox>("RequireHttps")!.IsEffectivelyVisible);
        foreach (var theme in Enum.GetValues<BaseTheme>())
        {
            model.ThemeIndex = (int)theme;
            var history = window.FindControl<Button>("ClearHistory")!;
            history.BringIntoView();
            history.Focus();
            Press(window, PhysicalKey.Tab);
            Assert.True(window.FindControl<Button>("ClearSearchHistory")!.IsFocused);
            Capture(window, $"privacy-{theme}");
            var dialog = Open("ClearHistory");
            Press(dialog, PhysicalKey.Escape);
            Assert.Equal(2, state.Jobs().Count);
        }
        Approve("ClearSearchHistory");
        Assert.Empty(state.RecentSearches());
        Assert.Equal(2, state.Jobs().Count);
        Approve("ClearLogs");
        Assert.False(File.Exists(Path.Combine(Paths.Logs, "events.log")));
        Approve("ClearHistory");
        for (var i = 0; i < 100 && model.Jobs.Count > 1; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal("paused", Assert.Single(model.Jobs).Id);
        var notes = Open("AppVersion");
        var text = notes.FindControl<TextBlock>("Notes")!.Text!;
        Assert.StartsWith("v", text, StringComparison.Ordinal);
        Assert.Contains("v0.24.3", text, StringComparison.Ordinal);
        Assert.DoesNotContain("##", text, StringComparison.Ordinal);
        Press(notes, PhysicalKey.Escape);
        window.Close();

        ReleaseDialog Open(string name)
        {
            var button = window.FindControl<Button>(name)!;
            button.BringIntoView();
            button.Focus();
            Press(window, PhysicalKey.Enter);
            return Assert.Single(window.OwnedWindows.OfType<ReleaseDialog>());
        }

        void Approve(string name)
        {
            var dialog = Open(name);
            dialog.FindControl<Button>("Approve")!.Focus();
            Press(dialog, PhysicalKey.Enter);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [Theory]
    [InlineData(null, "/usr/lib/daunloader/Daunloader", AppPackage.Debian)]
    [InlineData("/opt/Daunloader.AppImage", "/tmp/app/Daunloader", AppPackage.AppImage)]
    [InlineData(null, "/work/bin/Daunloader", null)]
    public void LinuxChoosesTheInstalledFormat(string? image, string executable, AppPackage? expected) =>
        Assert.Equal(expected, LinuxUpdates.Detect(image, executable));
}
