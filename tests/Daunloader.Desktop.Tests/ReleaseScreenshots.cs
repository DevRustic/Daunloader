using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Daunloader.Core;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    [AvaloniaTheory]
    [InlineData(BaseTheme.Dark, "downloads-dark")]
    [InlineData(BaseTheme.Light, "downloads-light")]
    public void ReleaseScreenshots(BaseTheme theme, string label)
    {
        var queue = new SampleQueue(theme);
        var model = new ShellViewModel(queue, queue);
        var window = new MainWindow(model) { Width = 1080, Height = 750 };
        window.Show();
        window.SetRenderScaling(1.5);
        Press(window, PhysicalKey.Digit2, RawInputModifiers.Control);
        Assert.True(model.ShowQueue);
        model.Expand("alps");
        Assert.Equal(7, model.Rows.Count);
        Assert.Equal("2 downloads active", model.ActiveLabel);
        Assert.Equal("12 MB/s", model.Speed);
        Capture(window, label);

        window.Close();
        Dispatcher.UIThread.RunJobs();
        var exit = Assert.IsType<ExitDialog>(Assert.Single(window.OwnedWindows));
        exit.FindControl<Button>("Leave")!.Focus();
        Press(exit, PhysicalKey.Enter);
        Assert.False(window.IsVisible);
    }

    // Live transfer rates are transient. Supply the snapshot directly, without starting a scheduler.
    private sealed class SampleQueue(BaseTheme theme) : IStateStore, IPreferencesStore
    {
        private const long Mb = 1024 * 1024;
        public Preferences Read() => new(theme, MaxTransfers: 2, AutoRefresh: false);
        public void Save(Preferences preferences) => throw new NotSupportedException();

        public IReadOnlyList<DownloadJob> Jobs() =>
        [
            new("1", "alps", "Alps.zip.001", JobState.Completed, 800 * Mb, 800 * Mb, PackageName: "Alpine maps"),
            new("2", "alps", "Alps.zip.002", JobState.Active, 496 * Mb, 800 * Mb, BytesPerSecond: 8 * Mb),
            new("3", "alps", "Alps.zip.003", JobState.Active, 125 * Mb, 500 * Mb, BytesPerSecond: 4 * Mb),
            new("4", "guide", "Trail guide.pdf", JobState.Completed, 18 * Mb, 18 * Mb),
            new("5", "film", "Across the pass.mp4", JobState.Paused, 720 * Mb, 1920 * Mb),
            new("6", "audio", "Mountain birds.flac", JobState.Queued, 0, null)
        ];
        public IReadOnlyList<InstalledPlugin> Plugins() => [];
        public IReadOnlyList<string> RecentSearches(int offset = 0, int count = int.MaxValue) => [];
        public void PauseActiveJobs() { }
        public void Save(DownloadJob job) => throw new NotSupportedException();
        public void SaveJobs(IReadOnlyList<DownloadJob> jobs, IReadOnlyCollection<string>? removeIds = null) => throw new NotSupportedException();
        public void SaveOrder(IReadOnlyList<string> ids) => throw new NotSupportedException();
        public void Save(InstalledPlugin plugin) => throw new NotSupportedException();
        public void RememberSearch(string title, string? linkedTitle = null) => throw new NotSupportedException();
        public string? RecallTitle(string query) => null;
        public void ForgetSearch(string? title) => throw new NotSupportedException();
        public void RemovePlugin(string id) => throw new NotSupportedException();
        public void DisableManualPlugins() => throw new NotSupportedException();
    }
}
