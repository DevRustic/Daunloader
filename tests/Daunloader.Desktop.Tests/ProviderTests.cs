using Avalonia.Headless.XUnit;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    private sealed class SlowProvider : TestProvider
    {
        public List<string> Calls { get; } = [];
        public TaskCompletionSource<IReadOnlyList<Game>> Pending { get; } = new();
        public override Task<IReadOnlyList<Game>> SearchAsync(string query, bool suggestions, CancellationToken cancellationToken)
        {
            Calls.Add(query);
            return query == "old" ? Pending.Task : base.SearchAsync(query, suggestions, cancellationToken);
        }

        public override Task<IReadOnlyList<Game>> WeekAsync(DateOnly start, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Game>>(Enumerable.Range(0, 10).Select(i => new Game((uint)i, "Game", "", "", "", "",
                start.AddDays(i % 3), Popularity: i)).ToArray());
    }

    [AvaloniaFact]
    public async Task OnlyTitleQueriesDebounceAndStaleResponsesCannotReplaceNewOnes()
    {
        var provider = new SlowProvider();
        using var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), provider: provider);
        Assert.Equal(7, model.WeekGames.Count);
        Assert.All(model.WeekGames, game => Assert.True(game.Game.Popularity >= 3));
        Assert.True(model.WeekGames.SequenceEqual(model.WeekGames.OrderBy(g => g.Game.ReleaseDate)));
        model.ViewReleases();
        Assert.Equal(10, model.Results.Count);
        model.GoBack();
        foreach (var text in new[] { "or", "https://example.invalid/file", "magnet:?xt=test", "12345", "steam:123" })
            model.Query = text;
        await Task.Delay(455, TestContext.Current.CancellationToken);
        Assert.Empty(provider.Calls);
        model.Query = "old";
        await Task.Delay(475, TestContext.Current.CancellationToken);
        model.Query = "orb";
        model.Query = "orbit";
        await Task.Delay(475, TestContext.Current.CancellationToken);
        Assert.Equal(["old", "orbit"], provider.Calls);
        provider.Pending.SetResult([]);
        await Task.Yield();
        Assert.Equal(2, model.Suggestions.Count);
        model.Query = "orbi";
        Assert.Equal(2, model.Suggestions.Count);
        model.Query = "orbit";
        Assert.Equal(2, model.Suggestions.Count);
        model.Navigate(Page.Settings);
        Assert.Empty(model.Suggestions);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Time;
    }

    [Fact]
    public void SessionEvictsOldestAndExpiresAfterTenIdleMinutes()
    {
        var clock = new Clock();
        var cache = new SearchSession(clock);
        for (var i = 0; i < 33; i++)
            cache.Remember($"game{i}", true, [new((uint)i, $"game{i}", "", "", "", "unused", null)]);
        Assert.Null(cache.Recall("game0", true));
        Assert.Null(cache.Recall("game1", false));
        Assert.Empty(Assert.Single(cache.Recall("game1", true)!).Description);
        clock.Time += TimeSpan.FromMinutes(10);
        Assert.Empty(cache.Match("game"));
    }
}
