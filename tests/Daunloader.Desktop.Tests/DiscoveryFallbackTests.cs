// Check the paths from a title or store ID to an explicitly chosen source.
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    private sealed class QuerySource() : FixtureSource("fixture.search"), IGameSourceSearch
    {
        public GameQuery? Received { get; private set; }
        public Task<IReadOnlyList<SourceResult>> FindAsync(GameQuery game, CancellationToken cancellationToken)
        {
            Received = game;
            return Task.FromResult<IReadOnlyList<SourceResult>>([WebChoice]);
        }
    }

    private sealed class CatalogFixture(string name, params Game[] rows) : IGameProvider
    {
        public string Id => "fixture." + name;
        public IReadOnlyList<PluginSetting> Settings => [];
        public bool Offline { get; init; }
        public Task<IReadOnlyList<Game>>? Pending { get; init; }
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<Game>> PopularAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Game>>([]);
        public Task<IReadOnlyList<Game>> WeekAsync(DateOnly start, CancellationToken cancellationToken) => PopularAsync(cancellationToken);
        public Task<IReadOnlyList<Game>> SearchAsync(string query, bool suggestions, CancellationToken cancellationToken) =>
            Offline ? throw new HttpRequestException() : Pending ?? Task.FromResult<IReadOnlyList<Game>>(rows);
        public Task<Game?> DetailsAsync(uint id, bool steam, CancellationToken cancellationToken) =>
            Offline ? throw new HttpRequestException() : Task.FromResult(rows.FirstOrDefault(g => g.AppId == id));
    }

    [AvaloniaTheory]
    [InlineData(BaseTheme.Dark)]
    [InlineData(BaseTheme.Light)]
    public async Task CatalogRefreshButtonShowsProgressAndWakesOneSync(BaseTheme theme)
    {
        var state = new SqliteStateStore(Paths);
        var catalog = new SyncFixture();
        var provider = new IndexedGames(catalog, Paths, false);
        state.Save(new InstalledPlugin(provider.Id, "1.0.0", true, false));
        var model = new ShellViewModel(state, new JsonPreferences(Paths), provider: provider);
        model.ThemeIndex = (int)theme;
        var window = new MainWindow(model) { Width = 830, Height = 550 };
        window.Show();
        model.Navigate(Page.Plugins);
        var sync = Assert.IsType<CatalogSync>(Assert.Single(model.PluginRows).Sync);
        await Until(() => !sync.Busy);
        Assert.Equal("1 title indexed", sync.Count);
        Assert.Contains("Last synced", sync.LastSync);
        window.UpdateLayout();
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Refresh now");
        Capture(window, "catalog-idle-" + theme);
        button.Focus();
        Press(window, PhysicalKey.Enter);
        await Until(() => sync.Busy && catalog.Waiting);
        Assert.False(button.IsEffectivelyEnabled);
        sync.Refresh();
        Capture(window, "catalog-sync-" + theme);
        catalog.Next.SetResult(new([new(2, "Orbit II")], null));
        await Until(() => !sync.Busy);
        Assert.Equal("2 titles indexed", sync.Count);
        Assert.Equal(2, catalog.Calls);
        Assert.Null(sync.Error);
        Assert.Null(model.IndexStatus);
        window.Close();

        static async Task Until(Func<bool> ready)
        {
            for (var i = 0; i < 200 && !ready(); i++) await Task.Delay(20);
            Assert.True(ready());
        }
    }

    private sealed class SyncFixture : IGameIndexProvider
    {
        public string Id => "fixture.store";
        public GameIndexInfo Index { get; } = new("store", "Store", new Uri("https://example.invalid/app/"));
        public IReadOnlyList<PluginSetting> Settings => [];
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public TaskCompletionSource<GameIndexPage> Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public bool Waiting => Volatile.Read(ref Calls) > 1;
        public Task<GameIndexPage> ReadPageAsync(long since, uint after, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref Calls) == 1 ? Task.FromResult(new GameIndexPage([new(1, "Orbit")], null)) :
                Next.Task.WaitAsync(cancellationToken);
    }

    [AvaloniaTheory]
    [InlineData(BaseTheme.Dark)]
    [InlineData(BaseTheme.Light)]
    public void TitleOnlyNeedsNoMetadataAndOpensByKeyboard(BaseTheme theme)
    {
        var modern = new QuerySource();
        var classic = new FixtureSource("fixture.classic", WebChoice);
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), sources: [modern, classic]);
        model.ThemeIndex = (int)theme;
        var window = new MainWindow(model) { Width = 830, Height = 550 };
        window.Show();
        var box = window.FindControl<TextBox>("Search")!;
        box.Focus();
        window.KeyTextInput("Orbit Breaker");
        Press(window, PhysicalKey.Enter);
        Assert.Null(modern.Received);
        Assert.Empty(classic.Queries);
        var choice = window.FindControl<Button>("SearchTitleButton")!;
        Assert.True(choice.IsEffectivelyVisible && choice.IsEffectivelyEnabled);
        Capture(window, "title-choice-" + theme);
        choice.Focus();
        Press(window, PhysicalKey.Enter);
        Assert.True(model.SelectedGame!.Compact);
        Assert.False(model.HasDescription);
        Assert.Equal("Orbit Breaker", modern.Received!.Title);
        Assert.Null(modern.Received.ProviderId);
        Assert.Null(modern.Received.GameId);
        Assert.Empty(modern.Received.Stores);
        Assert.Equal(["Orbit Breaker"], classic.Queries);
        Assert.Equal(2, model.SourceButtons.Count);
        Assert.Equal(["Orbit Breaker"], new SqliteStateStore(Paths).RecentSearches());
        Capture(window, "title-open-" + theme);
        Press(window, PhysicalKey.Escape);
        Assert.True(model.ShowingResults);
        window.Close();
    }

    [AvaloniaFact]
    public async Task MissingSteamIdRemembersOnlyAnExplicitTitleAndClearsItWithHistory()
    {
        var source = new QuerySource();
        var state = new SqliteStateStore(Paths);
        using (var model = new ShellViewModel(state, new JsonPreferences(Paths), sources: [source]))
        {
            model.Query = "steam:123";
            await model.SubmitAsync();
            Assert.True(model.NeedsTitle);
            Assert.False(model.CanSearchTitle);
            model.ManualTitle = "https://example.invalid/private";
            model.SearchTitle();
            Assert.Null(source.Received);
            model.ManualTitle = "Orbit";
            model.SearchTitle();
            Assert.Null(source.Received!.GameId);
            Assert.Equal(new StoreIdentity("Steam", "123"), Assert.Single(source.Received.Stores));
        }
        using var restored = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), sources: [source]);
        restored.Query = "123";
        await restored.SubmitAsync();
        Assert.Equal("Orbit", restored.ManualTitle);
        restored.ForgetSearch(null);
        await restored.SubmitAsync();
        Assert.Equal("", restored.ManualTitle);
        Assert.Empty(state.RecentSearches());
    }

    [AvaloniaFact]
    public async Task SharedStoreIdsMergeAndPrioritySurvivesRestart()
    {
        static Game Row(uint id, string store) => new(id, "Same name", "", "", "", "", null,
            Stores: [new("Steam", new Uri("https://example.invalid/store"), store)]);
        var primary = new CatalogFixture("one", Row(1, "101"));
        var other = new CatalogFixture("two", Row(2, "101") with { Description = "Additional details" }, Row(1, "201"));
        var source = new QuerySource();
        var settings = new JsonPreferences(Paths);
        var state = new SqliteStateStore(Paths);
        using var model = new ShellViewModel(state, settings, provider: primary, additionalProviders: [other], sources: [source]);
        model.Query = "Same";
        await model.SubmitAsync();
        Assert.Equal([primary.Id, other.Id], model.Results.Select(g => g.ProviderId));
        model.OpenGame(model.Results[0]);
        Assert.Equal("Additional details", model.SelectedGame!.Game.Description);
        Assert.Equal(primary.Id, source.Received!.ProviderId);
        Assert.Equal("101", Assert.Single(source.Received.Stores).Id);
        model.GoBack();
        model.OpenGame(model.Results[1]);
        Assert.Equal(other.Id, source.Received!.ProviderId);
        Assert.Equal("201", Assert.Single(source.Received.Stores).Id);
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Settings);
        var order = window.FindControl<ItemsControl>("MetadataOrder")!;
        window.UpdateLayout();
        Assert.True(order.IsEffectivelyVisible);
        Assert.Equal(2, order.ItemCount);
        var handle = order.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("grip"));
        handle.Focus();
        Press(window, PhysicalKey.ArrowDown);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(other.Id, model.MetadataRows[0].Id);
        Capture(window, "metadata-order");
        window.Close();
        using var restored = new ShellViewModel(state, settings, provider: primary, additionalProviders: [other]);
        restored.Query = "Same";
        await restored.SubmitAsync();
        Assert.Equal([other.Id, other.Id], restored.Results.Select(g => g.ProviderId));
        Assert.Equal(other.Id, restored.MetadataRows[0].Id);
    }

    [AvaloniaFact]
    public async Task TitleOnlyChoiceWinsOverALateCatalogReply()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<Game>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new CatalogFixture("slow") { Pending = pending.Task };
        var source = new QuerySource();
        using var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), provider: slow, sources: [source]);
        model.Query = "Orbit: 23";
        var lookup = model.SubmitAsync();
        Assert.True(model.CanSearchTitle);
        model.SearchTitle();
        pending.SetResult([]);
        await lookup;
        Assert.Equal("Orbit: 23", model.SelectedGame!.Game.Title);
        Assert.Equal("Orbit: 23", source.Received?.Title);
        Assert.False(model.ShowingResults);
    }

    private sealed class RefreshFixture : IGameIndexProvider
    {
        public string Id => "fixture.refresh";
        public GameIndexInfo Index { get; } = new("store", "Store", new Uri("https://example.invalid/app/"));
        public IReadOnlyList<PluginSetting> Settings => [];
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public int Calls;
        public bool Waiting => Volatile.Read(ref Calls) >= 3;
        public TaskCompletionSource<GameIndexPage> Refresh { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<GameIndexPage> ReadPageAsync(long since, uint after, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref Calls) switch
            {
                1 => Task.FromResult(new GameIndexPage([new(1, "Orbit")], null)),
                2 => Task.FromResult(new GameIndexPage([new(1, "Orbit Updated")], 2)),
                _ => Refresh.Task.WaitAsync(cancellationToken)
            };
    }

    [AvaloniaFact]
    public async Task SearchDoesNotReuseCachedTitlesWhileCatalogRefreshes()
    {
        var state = new SqliteStateStore(Paths);
        var fixture = new RefreshFixture();
        var index = new IndexedGames(fixture, Paths, false);
        state.Save(new InstalledPlugin(index.Id, "1.0.0", true, false));
        using var model = new ShellViewModel(state, new JsonPreferences(Paths), provider: index);
        var sync = Assert.IsType<CatalogSync>(Assert.Single(model.PluginRows).Sync);
        await Until(() => !sync.Busy);
        model.Query = "Orbit";
        await model.SubmitAsync();
        Assert.Equal("Orbit", Assert.Single(model.Results).Game.Title);
        sync.Refresh();
        await Until(() => sync.Busy && fixture.Waiting);
        model.Query = "Orbit";
        await model.SubmitAsync();
        Assert.Equal("Orbit Updated", Assert.Single(model.Results).Game.Title);
        Assert.Equal(3, fixture.Calls);
        fixture.Refresh.SetResult(new([new(2, "Orbit Two")], null));
        await Until(() => !sync.Busy);

        static async Task Until(Func<bool> ready)
        {
            for (var i = 0; i < 200 && !ready(); i++) await Task.Delay(20);
            Assert.True(ready());
        }
    }

    [AvaloniaFact]
    public async Task CatalogFailureDoesNotStopFallbackOrBecomeANoMatch()
    {
        var down = new CatalogFixture("down") { Offline = true };
        var source = new QuerySource();
        using var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), provider: down,
            sources: [source], additionalProviders: [new TestProvider()]);
        model.Query = "Orbit";
        await model.SubmitAsync();
        Assert.NotEmpty(model.Results);
        Assert.Contains("unavailable", model.LookupMessage);
        Assert.Null(source.Received);
        model.Query = "Missing game";
        await model.SubmitAsync();
        Assert.Contains("unavailable", model.LookupMessage);
        model.SearchTitle();
        Assert.Equal("Missing game", source.Received?.Title);
    }
}
