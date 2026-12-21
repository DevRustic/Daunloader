using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    private class FixtureSource(string id, params SourceResult[] matches) : IPackageSource, IFileListReader, IListingImporter
    {
        public string Id => id;
        public SourceResult ReadListing(string title, string html) => throw new NotSupportedException();
        public IReadOnlyList<SourceInfo> Sources { get; init; } = [];
        public bool Delay { get; set; }
        public IReadOnlyList<PluginSetting> Settings => [];
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public List<string> Queries { get; } = [];
        public IReadOnlyList<SourceFile> Files { get; init; } = [];
        public Task<IReadOnlyList<SourceFile>> FilesAsync(Uri mirror, CancellationToken cancellationToken) => Task.FromResult(Files);
        public List<FileListRequest> FileLists { get; } = [];
        public Task<IReadOnlyList<SourceFile>> ReadFileListAsync(FileListRequest request, CancellationToken cancellationToken)
        {
            FileLists.Add(request);
            if (request.Links == null) throw new FileListException(FileListIssue.Unreadable);
            return Task.FromResult(Files);
        }

        public Task<Uri> ResolveAsync(Uri page, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public TaskCompletionSource<IReadOnlyList<SourceResult>> Pending { get; } = new();
        public CancellationToken Token { get; private set; }

        public Task<IReadOnlyList<SourceResult>> SearchAsync(string title, CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            Queries.Add(title);
            if (id == "fixture.offline") throw new HttpRequestException();
            if (id == "fixture.busy") throw new HttpRequestException(null, null, System.Net.HttpStatusCode.TooManyRequests);
            return Delay ? Pending.Task : Task.FromResult<IReadOnlyList<SourceResult>>(matches);
        }
    }

    private static readonly SourceResult TorrentChoice = new("Orbit Breaker · Community edition",
        new Uri("magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567&dn=Orbit+Breaker"), SourceAction.Magnet, "OpenStudio · 12 seeders");
    private static readonly SourceResult WebChoice = new("Orbit Breaker", new Uri("https://example.invalid/orbit"),
        SourceAction.Page, "example.invalid");

    private sealed class CatalogWithStores : TestProvider
    {
        public override async Task<Game?> DetailsAsync(uint id, bool steam, CancellationToken cancellationToken)
        {
            var game = await base.DetailsAsync(id, steam, cancellationToken);
            return game == null ? null : game with
            {
                PageUrl = new Uri("https://catalog.invalid/games/fixture"),
                Stores = [new("Steam", new Uri("https://example.invalid/store"), "1234"),
                    new("GOG", new Uri("https://example.invalid/gog")), new("Epic Games Store", new Uri("https://example.invalid/epic"))],
                Description = "Explore a chain of abandoned space stations and bring their orbital relays back online."
            };
        }
    }

    private static SourceResult WithListing(string key) => TorrentChoice with
    {
        SourceKey = key,
        Alternatives = [new("Open listing", WebChoice.Target, SourceAction.Page),
            new("Unsafe", new Uri("file:///unsafe"), SourceAction.Page)]
    };

    [AvaloniaFact]
    public async Task SourcesAppearOnlyAfterSelectionAndTheMenuRequiresAnExplicitChoice()
    {
        var source = new FixtureSource("fixture.torrents", WithListing("a"), WithListing("a"), WithListing("b"))
        {
            Sources = [new("a", "TPB: OpenStudio", "M11 1V15H2L11 1 M13 3L22 15H13Z M1 17H23L19 22H5Z"),
                new("b", "TPB: DevTeam", "M11 1V15H2L11 1 M13 3L22 15H13Z M1 17H23L19 22H5Z")]
        };
        var recorder = new RecordingClient();
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), provider: new CatalogWithStores(),
            sources: [source, new FixtureSource("fixture.game-pages", WebChoice)]);
        var window = new MainWindow(model, torrents: recorder);
        window.Show();
        model.ViewPopular();
        model.ViewReleases();
        model.GoBack();
        model.Query = "Orbit";
        await Task.Delay(450, TestContext.Current.CancellationToken);
        Assert.NotEmpty(model.Suggestions);
        await model.SubmitAsync();
        Capture(window, "results-no-sources");
        Assert.Empty(source.Queries);
        Assert.Empty(model.SourceButtons);
        var game = window.FindControl<ItemsControl>("ResultRows")!.GetVisualDescendants().OfType<Button>().First();
        game.Focus();
        Press(window, PhysicalKey.Enter);
        Assert.Equal(["Orbit Breaker"], source.Queries);
        Assert.True(model.ShowingGame);
        Assert.False(model.ShowingResults || model.CheckingSources);
        Assert.Equal("Back to list", model.BackLabel);
        Assert.Equal(3, model.SourceButtons.Count);
        Assert.Equal(2, Assert.Single(model.SourceButtons[0].Listings).Options.Count);
        Capture(window, "sources-dark");
        var controls = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        var id = Assert.Single(controls, b => b.Content as string == "4000000010");
        var store = controls.First(b => b.DataContext is StoreLink);
        var magnet = controls.First(b => b.DataContext is SourceButton);
        Assert.True(id.TranslatePoint(default, window)!.Value.Y < store.TranslatePoint(default, window)!.Value.Y);
        Assert.True(store.TranslatePoint(default, window)!.Value.Y < magnet.TranslatePoint(default, window)!.Value.Y);
        ClickControl(window, magnet);
        var prompt = Assert.IsType<SourceDialog>(Assert.Single(window.OwnedWindows));
        Assert.Equal("Torrent client · System default", prompt.FindControl<TextBlock>("TorrentNotice")!.Text);
        Assert.Empty(recorder.Sent);
        Assert.Contains(prompt.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Open listing");
        CaptureMenu(prompt, "source-options");
        Press(prompt, PhysicalKey.Escape);
        Assert.Empty(window.OwnedWindows);
        Assert.Empty(recorder.Sent);
        model.ThemeIndex = (int)BaseTheme.Light;
        window.Width = 830;
        window.Height = 510;
        Capture(window, "sources-light");
        magnet.Focus();
        Press(window, PhysicalKey.Enter);
        prompt = Assert.IsType<SourceDialog>(Assert.Single(window.OwnedWindows));
        prompt.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Open magnet").Focus();
        Press(prompt, PhysicalKey.Enter);
        Assert.Equal(TorrentChoice.Target.OriginalString, Assert.Single(recorder.Sent));
        Assert.Empty(model.Jobs);
        model.GoBack();
        Assert.True(model.ShowingResults);
        Assert.Empty(model.SourceButtons);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SourcesIgnoreRawQueriesAndIdsAndLateResponsesCannotReplaceANewerGame()
    {
        var delayed = new FixtureSource("fixture.archive", WebChoice) { Delay = true };
        using var offline = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), sources: [delayed]);
        offline.Query = "Orbit";
        await offline.SubmitAsync();
        Assert.Empty(delayed.Queries);
        using var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [delayed, new FixtureSource("fixture.busy")]);
        model.Query = "igdb:4000000001";
        await model.SubmitAsync();
        Assert.Empty(delayed.Queries);
        model.OpenGame(Assert.Single(model.Results));
        Assert.True(model.CheckingSources);
        var cancel = delayed.Token;
        model.GoBack();
        Assert.True(cancel.IsCancellationRequested);
        delayed.Delay = false;
        await model.ChooseSearchAsync(new SearchChoice("Orbit Breaker", 4000000010));
        delayed.Pending.SetResult([]);
        await Task.Yield();
        Assert.Equal(["Ember Ridge", "Orbit Breaker"], delayed.Queries);
        Assert.Equal("Orbit Breaker", model.SelectedGame?.Game.Title);
        Assert.Single(model.SourceButtons);
        Assert.Contains("busy", model.SourceStatus);
        Assert.False(model.CheckingSources);
    }

    [AvaloniaFact]
    public void SourceLimitAndPriorityApplyAcrossPluginsAndSurviveRestart()
    {
        var rows = Enumerable.Range(1, 6).Select(i => new SourceInfo($"key{i}", $"Account {i}")).ToArray();
        var source = new FixtureSource("fixture.multi", rows.Reverse().Select(r => WithListing(r.Key)).ToArray()) { Sources = rows };
        var second = new FixtureSource("fixture.index", WebChoice) { Sources = [new("", "Index", Priority: 2)] };
        ShellViewModel Model() => new(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [source, second]);
        var model = Model();
        var window = new MainWindow(model);
        window.Show();
        model.OpenGame(model.PopularGames[0]);
        Assert.Equal(["Index", "Account 1", "Account 2", "Account 3", "Account 4"], model.SourceButtons.Select(r => r.Source.Info.Label));
        model.Navigate(Page.Settings);
        var options = window.FindControl<ItemsControl>("SourceOrder")!;
        Border Handle(string label) => options.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("grip") && b.DataContext is SourceRow row && row.Info.Label == label);
        var limit = window.FindControl<ComboBox>("SourceLimit")!;
        window.UpdateLayout();
        options.BringIntoView();
        Capture(window, "source-order");
        limit.SelectedIndex = 1;
        Handle("Account 1").Focus();
        Press(window, PhysicalKey.ArrowUp);
        Assert.Equal("Account 1", model.SourceRows[0].Info.Label);
        window.UpdateLayout();
        var start = Handle("Account 2").TranslatePoint(new Point(14, 16), window)!.Value;
        var end = Handle("Account 1").TranslatePoint(new Point(14, 16), window)!.Value;
        window.MouseMove(start, RawInputModifiers.None);
        window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Account 2", model.SourceRows[0].Info.Label);
        Assert.Single(source.Queries);
        var backup = JsonPreferences.Export(model.Preferences);
        Assert.DoesNotContain("key1", backup, StringComparison.Ordinal);
        Assert.Equal(2, JsonPreferences.Import(backup, new Preferences()).SourceLimit);
        window.Close();
        using var restored = Model();
        restored.OpenGame(restored.PopularGames[0]);
        Assert.Equal(["Account 2", "Account 1"], restored.SourceButtons.Select(r => r.Source.Info.Label));
    }

    [AvaloniaFact]
    public async Task MultipleReleasesShareOneButtonAndReturnTheSelectedListing()
    {
        var second = new Uri("https://example.invalid/second");
        var source = new FixtureSource("fixture.index", WebChoice, WebChoice with { Target = second, Title = "Second" });
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [source]);
        var window = new MainWindow(model);
        window.Show();
        model.OpenGame(model.PopularGames[0]);
        var result = Assert.Single(model.SourceButtons);
        Assert.True(result.HasOptions && result.Preferred);
        var dialog = new SourceDialog(result, null);
        var selection = dialog.ShowDialog<SourceOption?>(window);
        Dispatcher.UIThread.RunJobs();
        var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext is SourceOption).ToArray();
        Assert.Equal(2, buttons.Length);
        ClickControl(dialog, buttons[1]);
        Assert.Equal(second, (await selection)?.Target);
        window.Close();
    }

    private static void CaptureMenu(Window popup, string name)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = popup.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_FRAMES") is { Length: > 0 } path)
            frame.Save(Path.Combine(path, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    [AvaloniaFact]
    public async Task ListingOpensWithoutClosingTheSourceMenu()
    {
        var opened = new List<Uri>();
        var source = new FixtureSource("fixture.sample", WithListing(""));
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [source]);
        var window = new MainWindow(model);
        window.Show();
        model.OpenGame(model.PopularGames[0]);
        var dialog = new SourceDialog(Assert.Single(model.SourceButtons), null, opened.Add);
        var selection = dialog.ShowDialog<SourceOption?>(window);
        Dispatcher.UIThread.RunJobs();
        ClickControl(dialog, dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Open listing"));
        Assert.Equal(WebChoice.Target, Assert.Single(opened));
        Assert.True(dialog.IsVisible);
        Assert.False(selection.IsCompleted);
        Press(dialog, PhysicalKey.Escape);
        Assert.Null(await selection);
        window.Close();
    }

    [AvaloniaFact]
    public async Task BrowserAndSavedListingAreSeparateKeyboardChoicesInBothThemes()
    {
        var result = WebChoice with
        {
            Detail = "Open the game in your browser. Save the game page as HTML, then load it here.",
            Alternatives = [new("Load saved listing…", WebChoice.Target, SourceAction.ImportListing)]
        };
        var source = new FixtureSource("fixture.browser", result);
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [source]);
        var owner = new MainWindow(model);
        owner.Show();
        model.OpenGame(model.PopularGames[0]);
        var menu = Assert.Single(model.SourceButtons);
        Assert.Equal([SourceAction.Page, SourceAction.ImportListing], Assert.Single(menu.Listings).Options.Select(o => o.Action));
        foreach (var theme in new[] { BaseTheme.Dark, BaseTheme.Light })
        {
            model.ThemeIndex = (int)theme;
            var opened = new List<Uri>();
            var dialog = new SourceDialog(menu, null, opened.Add) { RequestedThemeVariant = owner.RequestedThemeVariant };
            var selection = dialog.ShowDialog<SourceOption?>(owner);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(theme.ToString(), dialog.ActualThemeVariant.ToString());
            CaptureMenu(dialog, $"browser-access-{theme}");
            Assert.Empty(opened);
            var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext is SourceOption).ToArray();
            buttons.Single(b => b.DataContext is SourceOption { Action: SourceAction.Page }).Focus();
            Press(dialog, PhysicalKey.Enter);
            Assert.Equal(result.Target, Assert.Single(opened));
            Assert.False(selection.IsCompleted);
            buttons.Single(b => b.DataContext is SourceOption { Action: SourceAction.ImportListing }).Focus();
            Press(dialog, PhysicalKey.Enter);
            Assert.Equal(SourceAction.ImportListing, (await selection)!.Action);
            Assert.Single(opened);
        }
        owner.Close();
    }

    [AvaloniaFact]
    public async Task PasteFallbackReviewsOnlySelectedHostLinksAndWaitsForConfirmation()
    {
        var page = new Uri("https://paste.example.org/?fixture#local");
        var choice = new SourceOption("Test mirror", page, SourceAction.Files) { FileHost = "files.example.org" };
        var result = WebChoice with { Alternatives = [choice, choice with { FileHost = "other.example.org" }] };
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [new FixtureSource("fixture.reader", result)]);
        var owner = new MainWindow(model);
        owner.Show();
        model.OpenGame(model.PopularGames[0]);
        Assert.Equal(3, Assert.Single(Assert.Single(model.SourceButtons).Listings).Options.Count);
        foreach (var theme in new[] { BaseTheme.Dark, BaseTheme.Light })
        {
            model.ThemeIndex = (int)theme;
            var provider = new FixtureSource("fixture.reader")
            {
                Files = [new("Orbit.zip", new Uri("https://files.example.org/item")),
                    new("Speech.bin", new Uri("https://files.example.org/extra"), "Speech")]
            };
            var opened = new List<Uri>();
            var popup = new SourceFilesDialog(provider, choice, "Orbit Breaker", _ => "Downloads", opened.Add)
            { RequestedThemeVariant = owner.RequestedThemeVariant };
            var selection = popup.ShowDialog<DownloadBatch?>(owner);
            Dispatcher.UIThread.RunJobs();
            var box = popup.FindControl<TextBox>("Links")!;
            var review = popup.FindControl<Button>("Review")!;
            var start = popup.FindControl<Button>("Start")!;
            Assert.True(box.IsVisible);
            Assert.Equal("Paste links for files.example.org.", popup.FindControl<TextBlock>("HostHint")!.Text);
            Assert.False(start.IsEnabled);
            Assert.False(review.IsEnabled);
            Assert.Empty(opened);
            CaptureMenu(popup, $"file-list-recovery-{theme}");
            popup.FindControl<Button>("OpenList")!.Focus();
            Press(popup, PhysicalKey.Enter);
            Assert.Equal(page.AbsoluteUri, Assert.Single(opened).AbsoluteUri);
            Assert.False(selection.IsCompleted);
            box.Text = "https://other.example.org/file.zip";
            Dispatcher.UIThread.RunJobs();
            review.Focus();
            Press(popup, PhysicalKey.Enter);
            Assert.Single(provider.FileLists);
            Assert.Contains("matched", popup.FindControl<TextBlock>("Issue")!.Text);
            box.Text = "Header\n- https://files.example.org/item#Orbit.zip\n- https://other.example.org/private.zip";
            Dispatcher.UIThread.RunJobs();
            review.Focus();
            Press(popup, PhysicalKey.Enter);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("https://files.example.org/item#Orbit.zip", provider.FileLists.Last().Links);
            Assert.False(selection.IsCompleted);
            Assert.False(box.IsEffectivelyVisible);
            Assert.True(start.IsEnabled);
            Assert.Equal("Download 1 file", start.Content);
            start.Focus();
            Press(popup, PhysicalKey.Enter);
            Assert.Equal("Orbit.zip", Assert.Single((await selection)!.Items).FileName);
        }
        owner.Close();
    }

    [AvaloniaFact]
    public void EveryExpanderUsesTheWindowPaletteInsideItsHeaderTemplate()
    {
        var expander = new Expander { Header = "Shared dependencies", Content = new TextBlock { Text = "Example" } };
        var window = new Window { Width = 360, Height = 200, Content = expander };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var toggle = Assert.Single(expander.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>());
        var background = toggle.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ToggleButtonBackground");
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Dark, Avalonia.Styling.ThemeVariant.Light })
        {
            window.RequestedThemeVariant = theme;
            Dispatcher.UIThread.RunJobs();
            var point = toggle.TranslatePoint(new Point(30, 16), window)!.Value;
            window.MouseMove(point, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(toggle.IsPointerOver);
            Assert.Equal(window.FindResource(theme, "HoverBrush"), background.Background);
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(window.FindResource(theme, "TrackBrush"), background.Background);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            Assert.True(expander.IsExpanded);
            toggle.Focus();
            Press(window, PhysicalKey.Space);
            Assert.False(expander.IsExpanded);
        }
        window.Resources["HoverBrush"] = Brushes.Pink;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(Brushes.Pink, background.Background);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RequiredPartsStaySelectedAndOptionalGroupsStartUnchecked()
    {
        var provider = new FixtureSource("fixture.files")
        {
            Files = [
                new("Orbit.part01.rar", new Uri("https://example.invalid/a")),
                new("Orbit.part02.rar", new Uri("https://example.invalid/b")),
                new("Bonus.part01.rar", new Uri("https://example.invalid/c"), "Bonus content"),
                new("Bonus.part02.rar", new Uri("https://example.invalid/d"), "Bonus content"),
                new("Voice-pack.bin", new Uri("https://example.invalid/e"), "Voice pack")]
        };
        var owner = new Window();
        owner.Show();
        var option = new SourceOption("File host", WebChoice.Target, SourceAction.Files);
        var popup = new SourceFilesDialog(provider, option, "Orbit Breaker", _ => "Downloads");
        var selection = popup.ShowDialog<DownloadBatch?>(owner);
        Dispatcher.UIThread.RunJobs();
        var checks = popup.GetVisualDescendants().OfType<CheckBox>().ToArray();
        Assert.Equal(2, checks.Length);
        Assert.All(checks, check => Assert.False(check.IsChecked));
        var start = popup.FindControl<Button>("Start")!;
        Assert.Equal("Download 2 files", start.Content);
        checks[0].Focus();
        Press(popup, PhysicalKey.Space);
        Assert.Equal("Download 4 files", start.Content);
        CaptureMenu(popup, "part-selection");
        var expander = Assert.Single(popup.GetVisualDescendants().OfType<Expander>());
        var header = Assert.Single(expander.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>());
        header.Focus();
        Press(popup, PhysicalKey.Space);
        Assert.True(expander.IsExpanded);
        CaptureMenu(popup, "required-dark");
        popup.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
        CaptureMenu(popup, "required-light");
        start.Focus();
        Press(popup, PhysicalKey.Enter);
        var batch = await selection;
        Assert.NotNull(batch);
        Assert.Equal(provider.Files.Take(4).Select(f => f.Name), batch.Items.Select(i => i.FileName));
        owner.Close();
    }

    [AvaloniaFact]
    public void PageMenusKeepMirrorOrderAndKeyboardSelectionInBothThemes()
    {
        var listing = WebChoice with
        {
            Alternatives = [
                new("First mirror", new Uri("https://example.invalid/fast"), SourceAction.Page),
                new("Magnet", TorrentChoice.Target, SourceAction.Magnet),
                new("Second mirror", new Uri("https://example.invalid/data"), SourceAction.Page),
                new("Duplicate", new Uri("https://example.invalid/data"), SourceAction.Page),
                new("Rejected", new Uri("file:///bad"), SourceAction.Page)]
        };
        var source = new FixtureSource("fixture.mirrors", listing)
        {
            Sources = [new("", "Sample source", "M5 2H22L20 6H10L9 10H18L16 14H8L6 22H1Z")]
        };
        var client = new RecordingClient();
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [source]);
        var window = new MainWindow(model, torrents: client);
        window.Show();
        model.OpenGame(model.PopularGames[0]);
        var button = Assert.Single(model.SourceButtons);
        var options = Assert.Single(button.Listings).Options;
        Assert.Equal(["First mirror", "Magnet", "Second mirror", "Open listing"], options.Select(o => o.Label));
        Assert.Equal(WebChoice.Target, options[^1].Target);
        foreach (var theme in new[] { BaseTheme.Dark, BaseTheme.Light })
        {
            model.ThemeIndex = (int)theme;
            window.UpdateLayout();
            var items = window.FindControl<ItemsControl>("SourceButtons")!;
            Assert.Single(items.GetVisualDescendants().OfType<Button>()).Focus();
            Press(window, PhysicalKey.Enter);
            var popup = Assert.IsType<SourceDialog>(Assert.Single(window.OwnedWindows));
            CaptureMenu(popup, $"mirror-{theme}");
            Assert.Empty(client.Sent);
            if (theme == BaseTheme.Dark) Press(popup, PhysicalKey.Escape);
            else
            {
                popup.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.DataContext, options[1])).Focus();
                Press(popup, PhysicalKey.Enter);
            }
            Assert.Empty(window.OwnedWindows);
        }
        Assert.Equal(TorrentChoice.Target.OriginalString, Assert.Single(client.Sent));
        window.Close();
    }

    [AvaloniaFact]
    public async Task LongMenusKeepEveryHostAndAllowSelectionAfterScrolling()
    {
        var hosts = Enumerable.Range(1, 25).Select(i => new SourceOption($"Mirror {i}",
            new Uri($"https://example.invalid/mirror/{i}"), SourceAction.Page)).ToArray();
        var source = new FixtureSource("fixture.index", WebChoice with { Alternatives = hosts });
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new TestProvider(), sources: [source]);
        var window = new MainWindow(model);
        window.Show();
        model.OpenGame(model.PopularGames[0]);
        var dialog = new SourceDialog(Assert.Single(model.SourceButtons), null);
        var selection = dialog.ShowDialog<SourceOption?>(window);
        Dispatcher.UIThread.RunJobs();
        var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext is SourceOption).ToArray();
        Assert.Equal(hosts.Length + 1, buttons.Length);
        Assert.False(dialog.FindControl<TextBlock>("TorrentNotice")!.IsVisible);
        buttons[^2].Focus();
        buttons[^2].BringIntoView();
        Dispatcher.UIThread.RunJobs();
        Assert.True(buttons[^2].FindAncestorOfType<ScrollViewer>()!.Offset.Y > 0);
        Press(dialog, PhysicalKey.Enter);
        Assert.Equal(hosts[^1], await selection);
        window.Close();
    }

    [AvaloniaFact]
    public void DirectSourceFilesRequireApprovalAndInvalidTargetsAreDiscarded()
    {
        var source = new FixtureSource("fixture.files",
            new SourceResult("Local", new Uri("file:///unsafe"), SourceAction.Page),
            new SourceResult("Invalid", new Uri("magnet:?xt=invalid"), SourceAction.Magnet),
            new SourceResult("Credentials", new Uri("https://user@example.invalid/"), SourceAction.Download),
            new SourceResult("Direct", new Uri("https://example.invalid/fixture.zip"), SourceAction.Download));
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            enableTransfers: true, provider: new TestProvider(), sources: [source]);
        model.SelectFolder(Paths.Root);
        var window = new MainWindow(model);
        window.Show();
        model.OpenGame(model.PopularGames[0]);
        var rows = window.FindControl<ItemsControl>("SourceButtons")!;
        window.UpdateLayout();
        ClickControl(window, Assert.Single(rows.GetVisualDescendants().OfType<Button>()));
        var dialog = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Assert.Contains(Paths.Root, dialog.FindControl<TextBlock>("Notes")!.Text, StringComparison.Ordinal);
        Press(dialog, PhysicalKey.Escape);
        Assert.Empty(model.Jobs);
        window.Close();
    }
}
