using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Desktop.Tests;
using Daunloader.Infrastructure;

[assembly: AvaloniaTestApplication(typeof(TestApp))]

namespace Daunloader.Desktop.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
        {
            UseHeadlessDrawing = false
        });
}

public sealed partial class ShellTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("daunloader-shell-");
    private UserPaths Paths => new(directory.FullName);
    private ShellViewModel CreateModel() => new(new SqliteStateStore(Paths), new JsonPreferences(Paths), provider: new TestProvider());

    [AvaloniaFact]
    public void EmptyDashboardAndPersistentSearchRequireExplicitSubmission()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        Assert.True(model.Dashboard && model.NoPlugins && model.Empty);
        Assert.Equal("0 downloads active", model.ActiveLabel);
        Assert.Equal("0 B/s", model.Speed);
        Capture(window, "dashboard");
        Press(window, PhysicalKey.K, RawInputModifiers.Control);
        var search = window.FindControl<TextBox>("Search")!;
        Assert.True(search.IsFocused);
        window.KeyTextInput("123");
        Assert.Null(model.Feedback);
        Press(window, PhysicalKey.Enter);
        Assert.True(model.ShowingResults && model.NoResults);
        search.Text = "https://example.invalid/test";
        Assert.Null(model.Feedback);
        Press(window, PhysicalKey.Enter);
        Assert.Contains("No request", model.Feedback);
        search.Text = "test game";
        Press(window, PhysicalKey.Enter);
        Assert.True(model.NoResults);
        Assert.Equal("Results for “test game”", model.ResultsHeading);
        window.FindControl<Button>("DownloadsButton")!.Focus();
        Press(window, PhysicalKey.Enter);
        Assert.True(model.Downloads);
        Assert.Equal("test game", search.Text);
        Assert.True(search.IsEffectivelyVisible);
        Assert.Null(model.Feedback);
        Capture(window, "downloads");
        window.Close();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task DiscoveryPreservesQueueContextAndOpensOnlySubmittedGames()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        var search = window.FindControl<TextBox>("Search")!;
        search.Focus();
        window.KeyTextInput("orbit");
        Assert.False(model.Browsing);
        Press(window, PhysicalKey.Enter);
        Capture(window, "results");
        Assert.Equal(2, model.Results.Count);
        Assert.True(model.ShowingResults && !model.ShowQueue);
        var rows = window.FindControl<ItemsControl>("ResultRows")!;
        var first = rows.GetVisualDescendants().OfType<Button>().First();
        first.Focus();
        Press(window, PhysicalKey.Enter);
        Capture(window, "game");
        Assert.Equal("Orbit Breaker", model.SelectedGame?.Game.Title);
        Assert.True(search.IsEffectivelyVisible);
        window.FindControl<Button>("DiscoveryBack")!.Focus();
        Press(window, PhysicalKey.Enter);
        Assert.True(model.ShowingResults);
        Assert.Equal("orbit", search.Text);
        Press(window, PhysicalKey.Escape);
        Assert.True(model.ShowQueue);
        search.Focus();
        search.Text = "4000000001";
        Press(window, PhysicalKey.Enter);
        Assert.Equal("Ember Ridge", model.SelectedGame?.Game.Title);
        Assert.Empty(model.Jobs);
        model.Navigate(Page.Settings);
        Assert.False(model.Browsing || search.IsEffectivelyVisible);
        using var offline = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths));
        Assert.False(offline.PopularVisible || offline.CalendarVisible);
        offline.Query = "game";
        await offline.SubmitAsync();
        Assert.Contains("Plugins", offline.Feedback);
        Assert.False(offline.Browsing);
        window.Close();
    }

    [AvaloniaFact]
    public async Task DashboardPreviewsAndCalendarUseTheSameGamesAtBothSizes()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        void Click(string name)
        {
            window.FindControl<Button>(name)!.Focus();
            Press(window, PhysicalKey.Enter);
        }

        Capture(window, "preview");
        Assert.Equal(10, model.PreviewGames.Count());
        var preview = window.FindControl<ItemsControl>("PopularPreview")!;
        var tiles = preview.GetVisualDescendants().OfType<Button>().ToArray();
        Assert.Equal(10, tiles.Length);
        Assert.True(tiles.First().Bounds.Width is > 120 and < 195);
        tiles.First().Focus();
        Press(window, PhysicalKey.Enter);
        Assert.Equal("Ember Ridge", model.SelectedGame?.Game.Title);
        Click("DiscoveryBack");
        Click("AllPopular");
        Assert.Equal(21, model.Results.Count);
        Assert.True(model.ShowingGrid);
        Click("DiscoveryBack");
        var body = window.FindControl<ScrollViewer>("Body")!;
        body.Offset = new Vector(0, 660);
        Capture(window, "calendar-in-place");
        var offset = body.Offset.Y;
        Assert.True(offset > 400);
        var upcoming = window.GetVisualDescendants().OfType<Button>().Single(button =>
            button.DataContext is GameCard { Game.Title: "Sunroof Sundays" } && button.IsEffectivelyVisible);
        upcoming.Focus();
        Press(window, PhysicalKey.Enter);
        Capture(window, "upcoming");
        Assert.Equal("Sunroof Sundays", model.SelectedGame?.Game.Title);
        Click("DiscoveryBack");
        Capture(window, "calendar-back");
        Assert.InRange(body.Offset.Y, offset - 2, offset + 2);
        model.ShowPopular = false;
        Assert.True(model.CalendarVisible);
        window.FindControl<ScrollViewer>("Body")!.ScrollToHome();
        Capture(window, "calendar");
        var strip = window.FindControl<ItemsControl>("WeekStrip")!;
        var cards = strip.GetVisualDescendants().OfType<Button>().ToArray();
        Assert.Equal(7, cards.Length);
        Assert.Single(model.WeekGames, game => game.IsToday);
        Assert.All(cards, card => Assert.Equal(cards[0].Bounds.Y, card.Bounds.Y));
        var initial = model.WeekGames[0].Game.ReleaseDate;
        Click("PreviousWeek");
        Assert.Equal(initial?.AddDays(-7), model.WeekGames[0].Game.ReleaseDate);
        Assert.True(model.HasPrevious);
        Click("NextWeek");
        Assert.True(model.AtToday);
        Click("NextWeek");
        Assert.True(model.HasNext);
        Assert.Equal(initial?.AddDays(7), model.WeekGames[0].Game.ReleaseDate);
        Capture(window, "next-week");
        var next = strip.GetVisualDescendants().OfType<Button>().First();
        next.Focus();
        Press(window, PhysicalKey.Enter);
        Assert.Equal("Pond Crown", model.SelectedGame?.Game.Title);
        Click("DiscoveryBack");
        Assert.True(model.HasNext);
        Click("ThisWeek");
        Assert.True(model.AtToday);
        Click("AllReleases");
        Assert.True(model.ShowingGrid);
        Assert.False(model.CanSort);
        Assert.All(model.Results, card => Assert.True(card.ShowDate));
        Capture(window, "all-releases");
        Assert.Equal(7, model.Results.Count);
        Assert.True(model.Results[0].Game.ReleaseDate < model.Results[^1].Game.ReleaseDate);
        Click("DiscoveryBack");
        model.ThemeIndex = 1;
        model.ShowActivity = false;
        window.Width = 830;
        window.Height = 510;
        Click("NextWeek");
        Capture(window, "small-calendar");
        Assert.Equal(7, strip.GetVisualDescendants().OfType<Button>().Count());
        model.ShowCalendar = false;
        model.ShowPopular = true;
        Capture(window, "small-light");
        Assert.Equal(8, model.PreviewGames.Count());
        model.Query = "4000000006";
        await model.SubmitAsync();
        Assert.Null(model.SelectedGame?.Rating);
        Assert.Contains("estimated", model.SelectedGame?.Release);
        Capture(window, "estimated");
        window.Close();
    }

    [AvaloniaFact]
    public void ReorderingSectionsChangesTheirActualPositionsAndSurvivesRestart()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Settings);
        Capture(window, "order-settings");
        var options = window.FindControl<ItemsControl>("SectionOrder")!;
        Border Handle(DashboardSection section) => options.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("grip") && b.DataContext is DashboardRow row && row.Section == section);
        var grip = Handle(DashboardSection.Calendar);
        var start = grip.TranslatePoint(new Point(14, 16), window)!.Value;
        var end = Handle(DashboardSection.Activity).TranslatePoint(new Point(14, 16), window)!.Value;
        window.MouseMove(start, RawInputModifiers.None);
        window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Capture(window, "drag");
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(DashboardSection.Calendar, model.DashboardRows[0].Section);
        Handle(DashboardSection.Calendar).Focus();
        Press(window, PhysicalKey.ArrowDown);
        Assert.Equal(DashboardSection.Calendar, model.DashboardRows[1].Section);
        Dispatcher.UIThread.RunJobs();
        Handle(DashboardSection.Calendar).Focus();
        Press(window, PhysicalKey.ArrowUp);
        Assert.True(model.DashboardRows[0].Shown);
        model.Navigate(Page.Dashboard);
        Capture(window, "calendar-first");
        var panel = window.FindControl<StackPanel>("DashboardPanel")!;
        Assert.Equal("CalendarSection", panel.Children[0].Name);
        Assert.True(panel.Children[0].Bounds.Y < panel.Children[1].Bounds.Y);
        model.ShowCalendar = false;
        model.ShowPopular = false;
        model.ShowActivity = model.ShowRecent = false;
        Assert.True(model.NoSections);
        model.ShowPopular = true;
        Assert.False(model.NoSections);
        window.Close();

        using var restored = CreateModel();
        Assert.Equal([DashboardSection.Calendar, DashboardSection.Activity, DashboardSection.Popular, DashboardSection.Recent],
            restored.DashboardRows.Select(row => row.Section));
        Assert.False(restored.ShowCalendar || restored.ShowRecent || restored.ShowActivity);
        Assert.True(restored.ShowPopular);
    }

    [AvaloniaFact]
    public async Task SearchOrderIsIndependentOfPopularGamesAndPersists()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Query = "orbit";
        await model.SubmitAsync();
        Assert.True(model.CanSort);
        var sort = window.FindControl<ComboBox>("SearchSort")!;
        sort.SelectedIndex = (int)SearchOrder.Newest;
        Assert.Equal("Pale Orbit", model.Results[0].Game.Title);
        sort.SelectedIndex = (int)SearchOrder.Title;
        Assert.Equal("Orbit Breaker", model.Results[0].Game.Title);
        sort.SelectedIndex = (int)SearchOrder.Newest;
        model.OpenGame(model.Results[0]);
        model.GoBack();
        Assert.Equal("Pale Orbit", model.Results[0].Game.Title);
        model.ViewPopular();
        Assert.False(model.CanSort);
        Assert.Equal("Ember Ridge", model.Results[0].Game.Title);
        window.Close();
        using var restored = CreateModel();
        restored.Query = "orbit";
        await restored.SubmitAsync();
        Assert.Equal("Pale Orbit", restored.Results[0].Game.Title);
        restored.SearchOrderIndex = (int)SearchOrder.Relevance;
        Assert.Equal("Orbit Breaker", restored.Results[0].Game.Title);
    }

    [AvaloniaFact]
    public async Task WeekSlidesSettleAndSettingsAllowHigherConcurrency()
    {
        var model = CreateModel();
        model.ShowPopular = false;
        var window = new MainWindow(model, () => { });
        window.Show();
        var next = window.FindControl<Button>("NextWeek")!;
        next.Focus();
        Press(window, PhysicalKey.Enter);
        var outgoing = window.FindControl<ItemsControl>("OutgoingWeek")!;
        Assert.True(outgoing.IsVisible);
        await Task.Delay(80, TestContext.Current.CancellationToken);
        Capture(window, "sliding");
        await Task.Delay(360, TestContext.Current.CancellationToken);
        Assert.False(outgoing.IsVisible);
        Assert.Null(outgoing.ItemsSource);
        Capture(window, "settled");
        model.Navigate(Page.Settings);
        Assert.Equal(4, model.Preferences.MaxTransfers);
        model.TransferIndex = 15;
        Assert.Equal(16, new JsonPreferences(Paths).Read().MaxTransfers);
        model.TransferIndex = 16;
        Assert.Equal(16, model.Preferences.MaxTransfers);
        Capture(window, "options");
        window.FindControl<ScrollViewer>("Body")!.ScrollToEnd();
        Capture(window, "about");
        window.Close();
    }

    [AvaloniaFact]
    public void ChartsUseQueueStateAndDoNotFillGapsAfterSleep()
    {
        var state = new SqliteStateStore(Paths);
        foreach (var status in Enum.GetValues<JobState>())
        {
            state.Save(new DownloadJob(status.ToString(), "pkg", "file", status, 1, 10,
                BytesPerSecond: status == JobState.Active ? 1048576 : 0));
        }

        var model = CreateModel();
        Assert.Equal(1, model.Paused);
        Assert.Equal(1, model.Failed);
        Assert.Equal("Idle", model.PeakLabel);
        Assert.Equal(0, model.BytesPerSecond); // Speed is live data and never restored from SQLite.
        var origin = Environment.TickCount64 / 1000 - 90;
        model.SampleSpeed(origin + 1, 1048576);
        var first = model.SpeedHistory;
        model.SampleSpeed(origin + 1, 1048576);
        Assert.Same(first, model.SpeedHistory);
        model.SampleSpeed(origin + 3, 1048576);
        Assert.Equal([1048576L, 0, 1048576], model.SpeedHistory.TakeLast(3));
        Assert.Equal("Peak 1 MB/s", model.PeakLabel);
        model.SampleSpeed(origin + 70, 1048576);
        Assert.Equal(61, model.SpeedHistory.Count);
        Assert.Equal(1048576, model.SpeedHistory.Sum());
        for (var i = 71; i <= 90; i++)
        {
            model.SampleSpeed(origin + i, 1048576 + i % 6 * 75000);
        }

        var window = new MainWindow(model);
        window.Show();
        Capture(window, "charts");
        var graph = Assert.Single(window.GetVisualDescendants().OfType<SpeedGraph>());
        Assert.Same(model.SpeedHistory, graph.Samples);
        Assert.Contains(model.SpeedHistory, value => value > 0);
        window.Close();
    }

    [AvaloniaFact]
    public void PluginSwitchPersistsAndKeepsTheSamePosition()
    {
        var state = new SqliteStateStore(Paths);
        state.Save(new InstalledPlugin("org.daunloader.example", "1.0.0", true, false));
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Plugins);
        Capture(window, "plugins-on");
        var toggle = Assert.Single(window.GetVisualDescendants().OfType<ToggleSwitch>());
        Assert.True(toggle.IsChecked);
        var location = toggle.TranslatePoint(default, window);
        toggle.Focus();
        Press(window, PhysicalKey.Space);
        Capture(window, "plugins-off");
        var updated = Assert.Single(window.GetVisualDescendants().OfType<ToggleSwitch>());
        Assert.Same(toggle, updated);
        Assert.False(updated.IsChecked);
        Assert.Equal("Example", Assert.Single(model.PluginRows).Name);
        Press(window, PhysicalKey.Space);
        Assert.True(Assert.Single(state.Plugins()).Enabled);
        Press(window, PhysicalKey.Space);
        Assert.Equal(location, updated.TranslatePoint(default, window));
        Assert.False(Assert.Single(state.Plugins()).Enabled);
        window.Close();
    }

    [AvaloniaFact]
    public void SettingsScrollOnlyMovesInTheDirectionRequested()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Settings);
        var body = window.FindControl<ScrollViewer>("Body")!;
        Assert.Contains("Daunloader v", model.AppVersionLabel);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.EndsWith("GNU GPLv3  ·  By: Rustic", StringComparison.Ordinal) == true);
        foreach (var height in new[] { 700, 510 })
        {
            window.Height = height;
            body.ScrollToHome();
            Capture(window, $"settings-{height}");
            var steps = 2 + (int)Math.Ceiling(body.Extent.Height / 30);
            for (var step = 0; step < steps; step++)
            {
                var before = body.Offset.Y;
                window.MouseWheel(new Point(620, 300), new Vector(0, -1), RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Assert.True(body.Offset.Y >= before);
                if (body.Offset.Y == before)
                {
                    break;
                }
            }

            Assert.InRange(body.Extent.Height - body.Viewport.Height - body.Offset.Y, -1, 1);
        }

        Assert.True(body.Offset.Y > 0);
        window.Close();
    }

    [AvaloniaFact]
    public void CustomColorPersistsAndMeetsContrastInBothThemes()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Settings);
        model.AccentIndex = (int)Accent.Custom;
        var input = window.FindControl<TextBox>("CustomInput")!;
        Assert.True(input.IsEffectivelyVisible);
        window.FindControl<Button>("PickColor")!.Focus();
        Press(window, PhysicalKey.Enter);
        var dialog = Assert.IsType<ColorDialog>(Assert.Single(window.OwnedWindows));
        dialog.FindControl<ColorView>("Picker")!.Color = Color.Parse("#8277FE");
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_FRAMES") is { Length: > 0 } path)
        {
            using var frame = dialog.CaptureRenderedFrame();
            frame!.Save(Path.Combine(path, "palette.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        dialog.FindControl<Button>("Apply")!.Focus();
        Press(dialog, PhysicalKey.Enter);
        Assert.Equal("#8277FE", model.CustomColor);
        input.Text = "#222222";
        CheckContrast(window, "AccentBrush", "SurfaceBrush");
        input.Text = "#FACB59";
        Capture(window, "custom");
        model.ThemeIndex = (int)BaseTheme.Light;
        CheckContrast(window, "AccentBrush", "SurfaceBrush");
        CheckContrast(window, "TextBrush", "SelectionBrush");
        input.Text = "#FA";
        window.Close();
        using var restored = CreateModel();
        Assert.Equal("#FACB59", restored.CustomColor);
        Assert.True(restored.CustomAccent);
    }

    [AvaloniaTheory]
    [InlineData(BaseTheme.Midnight, Accent.Teal)]
    [InlineData(BaseTheme.Graphite, Accent.Rose)]
    [InlineData(BaseTheme.Ivory, Accent.SteelBlue)]
    [InlineData(BaseTheme.Dark, Accent.Amber)]
    [InlineData(BaseTheme.Light, Accent.Amber)]
    [InlineData(BaseTheme.Dark, Accent.Coral)]
    [InlineData(BaseTheme.Light, Accent.Coral)]
    [InlineData(BaseTheme.Dark, Accent.Mint)]
    [InlineData(BaseTheme.Light, Accent.Mint)]
    [InlineData(BaseTheme.Dark, Accent.Violet)]
    [InlineData(BaseTheme.Light, Accent.Violet)]
    [InlineData(BaseTheme.Dark, Accent.Sky)]
    [InlineData(BaseTheme.Light, Accent.Sky)]
    [InlineData(BaseTheme.Dark, Accent.Teal)]
    [InlineData(BaseTheme.Dark, Accent.SteelBlue)]
    [InlineData(BaseTheme.Dark, Accent.Rose)]
    [InlineData(BaseTheme.Light, Accent.Teal)]
    [InlineData(BaseTheme.Light, Accent.SteelBlue)]
    [InlineData(BaseTheme.Light, Accent.Rose)]
    public void AppearancePersistsAndAllPagesRenderAtSmallSize(BaseTheme theme, Accent accent)
    {
        var model = CreateModel();
        var window = new MainWindow(model) { Width = 830, Height = 510 };
        window.Show();
        window.SetRenderScaling(1.5);
        model.Navigate(Page.Settings);
        window.FindControl<ComboBox>("ThemePicker")!.SelectedIndex = (int)theme;
        window.FindControl<ComboBox>("AccentPicker")!.SelectedIndex = (int)accent;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new Preferences(theme, accent), model.Preferences);
        var variant = theme is BaseTheme.Light or BaseTheme.Ivory ? "Light" : "Dark";
        Assert.Equal(variant, window.ActualThemeVariant.ToString());
        var surface = theme switch
        {
            BaseTheme.Midnight => "#111827",
            BaseTheme.Graphite => "#202122",
            BaseTheme.Ivory => "#FFFCF5",
            BaseTheme.Light => "#FAFBFD",
            _ => "#232732"
        };
        Assert.Equal(Color.Parse(surface), Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource(window.ActualThemeVariant, "SurfaceBrush")).Color);
        CheckContrast(window, "AccentBrush", "SurfaceBrush");
        Assert.Same(Application.Current!.Resources[$"{variant}{accent}"], window.Resources["AccentBrush"]);
        CheckContrast(window, "MutedBrush", "SurfaceBrush");
        CheckContrast(window, "MutedBrush", "InputBrush");
        CheckContrast(window, "TextBrush", "SideBrush");
        CheckContrast(window, "TextBrush", "SelectionBrush");
        foreach (var page in Enum.GetValues<Page>())
        {
            model.Navigate(page);
            Capture(window, $"{theme}-{accent}-{page}");
            Assert.True(window.FindControl<StackPanel>($"{page}Panel")!.IsEffectivelyVisible);
            var search = window.FindControl<TextBox>("Search")!;
            Assert.Equal(page is Page.Dashboard or Page.Downloads, search.IsEffectivelyVisible);
            if (search.IsEffectivelyVisible)
            {
                Assert.True(search.Bounds.Width > 400);
            }
            else
            {
                Press(window, PhysicalKey.K, RawInputModifiers.Control);
                Assert.False(search.IsFocused);
            }
        }

        model.ShowActivity = false;
        window.Close();
        using var restored = CreateModel();
        Assert.Equal(new Preferences(theme, accent, false), restored.Preferences);
    }

    private sealed class RecordingClient : ITorrentLauncher
    {
        public List<string> Sent { get; } = [];
        public bool Missing { get; set; }

        public void Open(TorrentTarget target, string? client)
        {
            if (Missing)
            {
                throw new InvalidOperationException();
            }

            Sent.Add(target.Value);
        }
    }

    [AvaloniaFact]
    public void TorrentsRequireConsentAndNeverBecomeInternalJobs()
    {
        var recorder = new RecordingClient();
        var model = CreateModel();
        var window = new MainWindow(model, torrents: recorder);
        window.Show();
        var search = window.FindControl<TextBox>("Search")!;
        void Submit(string text)
        {
            search.Focus();
            search.Text = text;
            Press(window, PhysicalKey.Enter);
        }

        void Approve()
        {
            var dialog = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
            dialog.FindControl<Button>("Approve")!.Focus();
            Press(dialog, PhysicalKey.Enter);
        }

        Submit("magnet:?xt=invalid");
        Assert.Empty(window.OwnedWindows);
        Assert.Contains("valid", model.Feedback);
        const string link = "magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567&dn=Review+item";
        Submit(link);
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Assert.Contains("Review item", prompt.FindControl<TextBlock>("Notes")!.Text);
        Press(prompt, PhysicalKey.Escape);
        Assert.Empty(recorder.Sent);
        Assert.Equal(link, search.Text);
        Submit(link);
        Approve();
        Assert.Equal(link, Assert.Single(recorder.Sent));
        Assert.True(string.IsNullOrEmpty(search.Text));
        Assert.Empty(model.Jobs);
        model.Navigate(Page.Downloads);
        var file = Path.Combine(directory.FullName, "Test file.torrent");
        Submit(file);
        Assert.Empty(window.OwnedWindows);
        File.WriteAllText(file, "fixture");
        model.SelectClient("Test client");
        Assert.Equal("Test client", new JsonPreferences(Paths).Read().TorrentClient);
        Submit(file);
        Approve();
        Assert.Equal(file, recorder.Sent[1]);
        recorder.Missing = true;
        Submit(link);
        Approve();
        Assert.Contains("Settings", model.Feedback);
        Assert.Equal(2, recorder.Sent.Count);
        Assert.Equal(link, search.Text);
        Assert.Empty(model.Jobs);
        Capture(window, "torrent-recovery");
        Assert.True(window.FindControl<TextBlock>("FeedbackMessage")!.IsEffectivelyVisible);
        model.SelectClient(null);
        model.Navigate(Page.Settings);
        window.FindControl<ScrollViewer>("Body")!.ScrollToHome();
        Capture(window, "torrent-settings");
        window.Close();
        Assert.Null(new JsonPreferences(Paths).Read().TorrentClient);
    }

    [AvaloniaFact]
    public void ImportWaitsForApprovalAndRendersPersistedTransfers()
    {
        var state = new SqliteStateStore(Paths);
        var link = new Uri("https://example.invalid/demo.zip");
        state.Save(new DownloadJob("a", "a", "Demo archive.zip", JobState.Paused, 43990000, 60000000, link));
        state.Save(new DownloadJob("b", "b", "Readme.txt", JobState.Completed, 3022, 3022, link));
        state.Save(new DownloadJob("c", "c", "Example.bin", JobState.Failed, 0, null, link, Error: "Server returned HTTP 503."));
        var model = new ShellViewModel(state, new JsonPreferences(Paths), enableTransfers: true);
        var window = new MainWindow(model);
        window.Show();
        model.SelectFolder(Paths.Root);
        model.TransferIndex = 2;
        model.Navigate(Page.Downloads);
        Capture(window, "queue");
        var search = window.FindControl<TextBox>("Search")!;
        search.Focus();
        search.Text = link.AbsoluteUri;
        Press(window, PhysicalKey.Enter);
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Assert.Contains("demo.zip", prompt.FindControl<TextBlock>("Notes")!.Text);
        Press(prompt, PhysicalKey.Escape);
        Assert.Equal(3, state.Jobs().Count);
        Assert.Equal(3, new JsonPreferences(Paths).Read().MaxTransfers);
        window.Close();
    }

    [AvaloniaFact]
    public void RightClickPreservesSelectedRowsAndTargetsAnUnselectedRowAlone()
    {
        var state = new SqliteStateStore(Paths);
        state.Save(new DownloadJob("1", "1", "One.zip", JobState.Completed, 200, 200));
        state.Save(new DownloadJob("2", "2", "Two.txt", JobState.Completed, 80, 80));
        state.Save(new DownloadJob("3", "3", "Three.bin", JobState.Failed, 0, null,
            new Uri("https://example.invalid/three"), Error: "Interrupted"));
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        Capture(window, "alignment");
        var list = window.FindControl<ListBox>("TransferList")!;
        var first = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0));
        var third = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(2));
        var cells = first.GetVisualDescendants().OfType<TextBlock>().ToArray();
        var labels = window.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("columnHeadings"))
            .Children.OfType<TextBlock>().ToArray();
        var values = new[] { cells.Single(t => t.Classes.Contains("filename")), cells.Single(t => t.Classes.Contains("status")),
            cells.Single(t => t.Text == "200 B") }.Concat(cells.Where(t => t.Classes.Contains("cell"))).ToArray();
        Assert.Equal(labels.Length, values.Length);
        for (var i = 0; i < labels.Length; i++)
        {
            var cell = values[i].TranslatePoint(default, window)!.Value;
            Assert.InRange(Math.Abs(labels[i].TranslatePoint(default, window)!.Value.X - cell.X), 0, 2);
            if (i != 2)
            {
                var center = values[i].TranslatePoint(new Point(0, values[i].Bounds.Height / 2), first)!.Value.Y;
                Assert.InRange(Math.Abs(center - first.Bounds.Height / 2), 0, 2);
            }
        }

        MenuFlyout RightClick(ListBoxItem item)
        {
            var border = item.GetVisualDescendants().OfType<Border>().Single(b => b.Child is Grid g && g.MinHeight == 54);
            var point = border.TranslatePoint(new Point(112, 22), window)!.Value;
            window.MouseMove(point, RawInputModifiers.None);
            window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            var menu = Assert.IsType<MenuFlyout>(Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(border));
            Assert.True(menu.IsOpen);
            Assert.Equal(PlacementMode.Pointer, menu.Placement);
            menu.Hide();
            Dispatcher.UIThread.RunJobs();
            return menu;
        }

        list.SelectedItems!.Add(model.Rows[0]);
        list.SelectedItems.Add(model.Rows[1]);
        var selected = RightClick(first);
        Assert.Equal(2, list.SelectedItems.Count);
        var more = Assert.Single(first.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("more"));
        more.Focus();
        Press(window, PhysicalKey.Enter);
        var dots = Assert.IsType<MenuFlyout>(Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(more));
        Assert.Equal(dots.Items.OfType<MenuItem>().Select(item => item.Header),
            selected.Items.OfType<MenuItem>().Select(item => item.Header));
        dots.Hide();
        Dispatcher.UIThread.RunJobs();
        var failed = RightClick(third);
        Assert.Same(model.Rows[2], Assert.Single(list.SelectedItems));
        Assert.Contains(failed.Items.OfType<MenuItem>(), item => "Retry".Equals(item.Header));
        Assert.DoesNotContain(failed.Items.OfType<MenuItem>(), item => "Remove from history".Equals(item.Header));
        window.Close();
    }

    [AvaloniaFact]
    public async Task RowsSelectTogetherAndDeletionRequiresApproval()
    {
        var state = new SqliteStateStore(Paths);
        foreach (var name in new[] { "One.zip", "Two.zip", "Three.txt" })
        {
            var file = Path.Combine(Paths.Root, name);
            File.WriteAllText(file, "book");
            state.Save(new DownloadJob(name, name, file, JobState.Completed, 4, 4));
        }

        var model = new ShellViewModel(state, new JsonPreferences(Paths), enableTransfers: true);
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        var list = window.FindControl<ListBox>("TransferList")!;
        Capture(window, "before-selection");
        var first = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0));
        var point = first.TranslatePoint(new Point(116, 23), window)!.Value;
        window.MouseMove(point, RawInputModifiers.None);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        Assert.Single(list.SelectedItems!);
        point = new Point(point.X, point.Y + first.Bounds.Height);
        window.MouseMove(point, RawInputModifiers.Control);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        Assert.Equal(2, list.SelectedItems!.Count);
        Assert.Equal("Actions (2)", window.FindControl<Button>("SelectedActions")!.Content);
        Capture(window, "selected");
        var more = Assert.Single(first.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("more"));
        more.Focus();
        Press(window, PhysicalKey.Enter);
        var menu = Assert.IsType<MenuFlyout>(Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(more));
        Assert.True(menu.IsOpen);
        Assert.Contains(menu.Items.OfType<MenuItem>(), item => "Remove from history".Equals(item.Header));
        var delete = Assert.Single(menu.Items.OfType<MenuItem>(), item => "Delete…".Equals(item.Header));
        menu.Hide();
        delete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Press(prompt, PhysicalKey.Escape);
        Assert.Equal(3, state.Jobs().Count);
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Jobs) && model.Jobs.Count == 1) removed.TrySetResult();
        };
        first.Focus();
        Press(window, PhysicalKey.Delete);
        prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        prompt.FindControl<Button>("Approve")!.Focus();
        Press(prompt, PhysicalKey.Enter);
        await removed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Single(model.Rows);
        Assert.Equal("Three.txt", Assert.Single(state.Jobs()).Name);
        Assert.True(File.Exists(Path.Combine(Paths.Root, "Three.txt")));
        Assert.False(File.Exists(Path.Combine(Paths.Root, "One.zip")));
        Assert.False(File.Exists(Path.Combine(Paths.Root, "Two.zip")));
        window.Close();
    }

    [AvaloniaFact]
    public void GroupTotalsExpandAndFailedStatusHasDetails()
    {
        var state = new SqliteStateStore(Paths);
        var link = new Uri("https://example.invalid/demo.zip");
        state.Save(new DownloadJob("p1", "pack", "Audio.zip", JobState.Completed, 10000000, 10000000, PackageName: "Demo collection"));
        state.Save(new DownloadJob("p2", "pack", "Extras.zip", JobState.Paused, 20000000, 80000000, link, PackageName: "Demo collection"));
        state.Save(new DownloadJob("a", "a", "City map.png", JobState.Completed, 620123, 620123));
        state.Save(new DownloadJob("b", "b", "Manual.pdf", JobState.Failed, 0, null, link, Error: "Server returned HTTP 503."));
        state.Save(new DownloadJob("c", "c", "Soundtrack.flac", JobState.Active, 24000000, 40000000, link, BytesPerSecond: 1400000));
        state.Save(new DownloadJob("d", "d", "Cover art.png", JobState.Queued, 0, null, link));
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        var group = model.Rows[0];
        Assert.Equal(5, model.Rows.Count);
        Assert.Equal(100d / 3, group.Job.Progress, 3);
        model.Expand(group.Job.PackageId);
        Assert.Equal(7, model.Rows.Count);
        Capture(window, "package");
        var list = window.FindControl<ListBox>("TransferList")!;
        var row = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(4));
        var status = Assert.Single(row.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("status"));
        Assert.Equal("Server returned HTTP 503.", ToolTip.GetTip(Assert.IsType<StackPanel>(status.Parent)));
        window.MouseMove(row.TranslatePoint(new Point(100, 22), window)!.Value, RawInputModifiers.None);
        Capture(window, "package-hover");
        Assert.Equal(1, Assert.Single(row.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("more")).Opacity);
        model.ThemeIndex = 1;
        Capture(window, "package-light");
        window.Close();
        Dispatcher.UIThread.RunJobs();
        var exit = Assert.IsType<ExitDialog>(Assert.Single(window.OwnedWindows));
        exit.FindControl<Button>("Leave")!.Focus();
        Press(exit, PhysicalKey.Enter);
    }

    [AvaloniaFact]
    public void MouseConfirmationDefersUninstallUntilTheWindowClosesAndWorkIsSaved()
    {
        var state = new SqliteStateStore(Paths);
        var job = new DownloadJob("active", "active", "book.bin", JobState.Active, 123, 200);
        state.Save(job);
        var model = CreateModel();
        var work = model.WorkToken;
        var closed = false;
        var requested = 0;
        var window = new MainWindow(model, () =>
        {
            Assert.True(closed);
            Assert.True(work.IsCancellationRequested);
            Assert.Equal(job with { State = JobState.Paused }, Assert.Single(state.Jobs()));
            requested++;
        });
        window.Closed += (_, _) => closed = true;
        window.Show();
        model.Navigate(Page.Settings);
        var uninstall = window.FindControl<Button>("UninstallButton")!;
        uninstall.Focus();
        Press(window, PhysicalKey.Enter);
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Press(prompt, PhysicalKey.Escape);
        Assert.False(closed);
        Assert.False(work.IsCancellationRequested);
        Assert.Equal(job, Assert.Single(state.Jobs()));
        Assert.Equal(0, requested);

        uninstall.Focus();
        Press(window, PhysicalKey.Enter);
        prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        var approve = prompt.FindControl<Button>("Approve")!;
        var clickCompleted = false;
        approve.Click += (_, _) =>
        {
            Assert.False(closed);
            Assert.Equal(0, requested);
            clickCompleted = true;
        };
        var center = approve.TranslatePoint(new Point(approve.Bounds.Width / 2, approve.Bounds.Height / 2), prompt)!.Value;
        prompt.MouseMove(center, RawInputModifiers.None);
        prompt.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
        prompt.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.True(clickCompleted);
        Assert.True(closed);
        Assert.Equal(1, requested);
    }

    [AvaloniaFact]
    public void ActiveWorkCanCancelThenConfirmExitAndPersistProgress()
    {
        var state = new SqliteStateStore(Paths);
        var job = new DownloadJob("item", "package", "example.bin", JobState.Active, 123, 200);
        state.Save(job);
        var model = CreateModel();
        var work = model.WorkToken;
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        var filters = window.FindControl<ListBox>("Filters")!;
        filters.SelectedIndex = 2;
        Assert.True(model.NoMatches);
        filters.SelectedIndex = 1;
        Assert.Equal(job, Assert.Single(model.VisibleJobs));
        Capture(window, "active");
        window.Close();
        Dispatcher.UIThread.RunJobs();
        var prompt = Assert.IsType<ExitDialog>(Assert.Single(window.OwnedWindows));
        Press(prompt, PhysicalKey.Escape);
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.IsVisible);
        Assert.Empty(window.OwnedWindows);
        Assert.False(work.IsCancellationRequested);
        Assert.Equal(job, Assert.Single(state.Jobs()));

        window.Close();
        Dispatcher.UIThread.RunJobs();
        prompt = Assert.IsType<ExitDialog>(Assert.Single(window.OwnedWindows));
        prompt.FindControl<Button>("Leave")!.Focus();
        Press(prompt, PhysicalKey.Enter);
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.IsVisible);
        Assert.True(work.IsCancellationRequested);
        Assert.Equal(job with { State = JobState.Paused }, Assert.Single(state.Jobs()));
    }

    [Theory]
    [InlineData("https://example.invalid/file", true)]
    [InlineData("file:///private.txt", false)]
    [InlineData("https://user:pass@example.invalid/file", false)]
    [InlineData("https://example.invalid/file extra", false)]
    [InlineData("magnet:?invalid", false)]
    public void ClipboardOffersOnlySingleEligibleLinks(string text, bool supported)
    {
        Assert.Equal(supported, ShellViewModel.IsClipboardLink(text));
        Assert.False(new Preferences().MonitorClipboard);
    }

    [AvaloniaFact]
    public void HistoryFilteringAndSortingDoNotMoveQueueOrSplitPackages()
    {
        var store = new SqliteStateStore(Paths);
        var now = DateTimeOffset.Now;
        var job = new DownloadJob("a", "a", "z.zip", JobState.Completed, 5, 5, Finished: now);
        store.SaveJobs([job, job with { Id = "b", PackageId = "b", FilePath = "A.txt", Finished = null },
            job with { Id = "c", PackageId = "c", FilePath = "B.bin", Finished = now.AddDays(-35) }]);
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        model.HistoryOrder = 3;
        Assert.Equal("A.txt", model.Rows[0].Name);
        Assert.Equal("a", store.Jobs()[0].Id);
        model.HistoryRange = 3;
        Assert.Equal("z.zip", Assert.Single(model.Rows).Name);
        model.HistoryRange = 0;
        model.HistorySearch = ".TXT";
        Assert.Contains("1 shown", model.HistoryTotals);
        model.ResetHistory();
        Assert.Equal(3, model.Rows.Count);
        Capture(window, "history");
        model.ShowEta = false;
        model.ShowSpeed = false;
        Press(window, PhysicalKey.F, RawInputModifiers.Control);
        Assert.True(window.FindControl<TextBox>("FindDownloads")!.IsFocused);
        Capture(window, "history-minimal");
        window.Close();
    }

    [AvaloniaFact]
    public void QueueHandlesSupportPointerAndKeyboardAndRespectSort()
    {
        var store = new SqliteStateStore(Paths);
        var uri = new Uri("https://example.invalid/fixture");
        store.Save(new DownloadJob("a", "a", "one.bin", JobState.Paused, 0, 50, uri));
        store.Save(new DownloadJob("b", "b", "two.bin", JobState.Paused, 0, 50, uri));
        var model = new ShellViewModel(store, new JsonPreferences(Paths), enableTransfers: true);
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        Capture(window, "priorities");
        Border Handle(string id) => window.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("priority") && b.DataContext is TransferRow row && row.Job.Id == id);
        var from = Handle("b").TranslatePoint(new Point(12, 14), window)!.Value;
        var to = Handle("a").TranslatePoint(new Point(12, 14), window)!.Value;
        window.MouseMove(from, RawInputModifiers.None);
        window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        Capture(window, "priority-drag");
        window.MouseUp(to, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("b", store.Jobs()[0].Id);
        Handle("b").Focus();
        Press(window, PhysicalKey.ArrowDown);
        Assert.Equal("a", store.Jobs()[0].Id);
        model.HistoryOrder = 3;
        Assert.All(model.Rows, row => Assert.False(row.CanMove));
        window.Close();
    }

    [AvaloniaFact]
    public void FileConditionsRenderDistinctlyAndIssuesCanBeFiltered()
    {
        var store = new SqliteStateStore(Paths);
        var job = new DownloadJob("1", "1", "check.txt", JobState.Completed, 80, 80, Condition: FileCondition.Missing);
        store.SaveJobs([job, job with { Id = "2", PackageId = "2", FilePath = "readme.txt", Condition = FileCondition.Changed },
            job with { Id = "3", PackageId = "3", FilePath = "backup.zip", Condition = FileCondition.ArchiveRemoved, ExtractedTo = "backup" },
            job with { Id = "4", PackageId = "4", FilePath = "broken.zip", Condition = FileCondition.Original, ExtractionError = "Invalid ZIP or parts" }]);
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        Capture(window, "file-status");
        Assert.Equal(["Missing", "Changed", "Extracted", "Extraction failed"], model.Rows.Select(j => j.Status));
        Assert.Equal(0, model.Rows[0].Progress);
        Assert.Equal("Archive removed", model.Rows[2].Subtitle);
        Assert.Equal("Invalid ZIP or parts", model.Rows[3].Subtitle);
        model.ThemeIndex = 1;
        Capture(window, "file-status-light");
        model.Filter(null, true);
        Assert.Equal(3, model.Rows.Count);
        model.Filter(JobState.Completed);
        Assert.Equal("Extracted", Assert.Single(model.Rows).Status);
        window.Close();
    }

    [AvaloniaFact]
    public async Task ExtractionFailureIsLocalToTheRowAndSurvivesRefresh()
    {
        var path = Path.Combine(Paths.Root, "broken.zip");
        File.WriteAllText(path, "broken");
        var store = new SqliteStateStore(Paths);
        store.Save(new DownloadJob("a", "a", path, JobState.Completed, 6, 6));
        using var model = new ShellViewModel(store, new JsonPreferences(Paths), paths: Paths, enableTransfers: true);
        await model.ExtractAsync(model.Jobs, Paths.Root);
        await model.CheckFilesAsync(model.Jobs, false);
        Assert.Null(model.Feedback);
        Assert.Equal("Extraction failed", Assert.Single(model.Rows).Status);
        Assert.Equal("Invalid ZIP or parts", Assert.Single(store.Jobs()).ExtractionError);
        var log = File.ReadAllText(Path.Combine(Paths.Logs, "events.log"));
        Assert.Contains("ExtractionFailed broken.zip | Invalid ZIP or parts", log);
        Assert.DoesNotContain(Paths.Root, log);
    }

    [AvaloniaFact]
    public void ColumnsFlyoutChangesPersistedPreferences()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Downloads);
        var trigger = window.FindControl<Button>("ColumnsButton")!;
        trigger.Focus();
        Press(window, PhysicalKey.Enter);
        var flyout = Assert.IsType<Flyout>(trigger.Flyout);
        var speed = Assert.IsType<StackPanel>(flyout.Content).Children.OfType<CheckBox>().First();
        Assert.True(speed.IsChecked);
        speed.IsChecked = false;
        Assert.False(new JsonPreferences(Paths).Read().ShowSpeed);
        flyout.Hide();
        window.Close();
    }

    [AvaloniaFact]
    public void ClipboardRecognitionIsOptInAndLeavesTypedTextAndTransfersAlone()
    {
        using var model = CreateModel();
        const string link = "https://example.invalid/data.txt";
        Assert.False(model.RecognizeLink(link));
        model.MonitorClipboard = true;
        Assert.False(model.RecognizeLink("not a link"));
        Assert.True(model.RecognizeLink(link));
        Assert.Equal(link, model.Query);
        model.Query = "existing search";
        Assert.False(model.RecognizeLink(link));
        Assert.Equal("existing search", model.Query);
        model.Query = null;
        Assert.True(model.RecognizeLink("magnet:?xt=urn:btih:0123456789012345678901234567890123456789"));
        Assert.Empty(model.Jobs);
        model.CloseToTray = true;
        Assert.True(model.Tray);
        Assert.False(model.MinimizeToTray);
        using var restored = CreateModel();
        Assert.True(restored.CloseToTray);
        restored.Tray = false;
        Assert.False(restored.CloseToTray);
    }

    [AvaloniaFact]
    public async Task ClickingEmptySearchRecognizesACopiedLinkWithoutSubmitting()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var search = window.FindControl<TextBox>("Search")!;
        const string link = "https://example.invalid/test.zip";
        var clipboard = window.Clipboard!;
        await clipboard.SetTextAsync(link);
        model.MonitorClipboard = true;
        var point = search.TranslatePoint(new Point(100, 15), window)!.Value;
        window.MouseMove(point, RawInputModifiers.None);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(link, model.Query);
        Assert.Empty(window.OwnedWindows);
        Assert.Empty(model.Jobs);
        window.Close();
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        if (window.IsVisible)
        {
            window.KeyReleaseQwerty(key, modifiers);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static void Capture(Window window, string label)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Assert.True(frame.PixelSize.Width >= 830 * window.RenderScaling);
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_FRAMES") is { Length: > 0 } path)
        {
            frame.Save(Path.Combine(path, label + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
    }

    private static void CheckContrast(Window window, string foreground, string background)
    {
        double Luminance(string key)
        {
            var color = Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource(window.ActualThemeVariant, key)).Color;
            static double Linear(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            return 0.2126 * Linear(color.R / 255d) + 0.7152 * Linear(color.G / 255d) + 0.0722 * Linear(color.B / 255d);
        }

        var a = Luminance(foreground);
        var b = Luminance(background);
        Assert.True((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05) >= 4.5);
    }

    public void Dispose() => directory.Delete(recursive: true);
}
