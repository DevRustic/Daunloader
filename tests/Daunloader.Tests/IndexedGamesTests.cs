// Test local catalog searches and refreshes with an offline paginated provider.
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

public sealed class IndexedGamesTests
{
    private sealed class IndexFixture : IGameIndexProvider
    {
        public string Id => "org.example.store";
        public GameIndexInfo Index { get; } = new("store", "Fixture", new Uri("https://example.invalid/app/"));
        public IReadOnlyList<PluginSetting> Settings => [];
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public List<(long Since, uint After)> Calls { get; } = [];
        public bool Offline { get; set; }

        public Task<GameIndexPage> ReadPageAsync(long since, uint after, CancellationToken cancellationToken)
        {
            Calls.Add((since, after));
            if (Offline) throw new HttpRequestException();
            if (since > 0) return Task.FromResult(new GameIndexPage([new(5, "Orbit Deluxe")], null));
            return Task.FromResult(after == 0
                ? new GameIndexPage([new(4, "Orbit 2"), new(5, "Orbit")], 5)
                : new GameIndexPage([new(6, "Mañana 100%")], null));
        }
    }

    private sealed class ChangingFixture : IGameIndexProvider
    {
        public string Id => "org.example.store";
        public GameIndexInfo Index { get; } = new("store", "Fixture", new Uri("https://example.invalid/app/"));
        public IReadOnlyList<PluginSetting> Settings => [];
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public List<(long Since, uint After)> Calls { get; } = [];
        public GameIndexEntry[][] Full { get; set; } = [];
        public GameIndexEntry[] Delta { get; set; } = [];

        public Task<GameIndexPage> ReadPageAsync(long since, uint after, CancellationToken cancellationToken)
        {
            Calls.Add((since, after));
            if (since > 0) return Task.FromResult(new GameIndexPage(Delta, null));
            var page = (int)after;
            return Task.FromResult(new GameIndexPage(Full[page], page + 1 < Full.Length ? (uint)(page + 1) : null));
        }
    }

    private sealed class Reports : List<IndexProgress>, IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => Add(value);
    }

    [Fact]
    public async Task ProgressCountsCommittedTitlesAndManualRefreshUsesTheLastGoodSync()
    {
        using var temp = new TestDirectory();
        var token = TestContext.Current.CancellationToken;
        var provider = new IndexFixture();
        var index = new IndexedGames(provider, temp.Paths, false);
        var start = DateTimeOffset.FromUnixTimeSeconds(100000);
        var reports = new Reports();
        await index.RefreshAsync(start, token, reports);
        Assert.Equal([new IndexProgress(0, null, 0), new(2, null, 1), new(3, start, 2)], reports);
        reports.Clear();
        await index.RefreshAsync(start.AddMinutes(1), token, reports);
        Assert.Equal(new IndexProgress(3, start, 0), Assert.Single(reports));
        Assert.Equal(2, provider.Calls.Count);
        await index.RefreshAsync(start.AddHours(1), token, reports, force: true);
        Assert.Equal((99940L, 0u), provider.Calls[^1]);
        Assert.Equal(new IndexProgress(3, start.AddHours(1), 1), reports[^1]);
        provider.Offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => index.RefreshAsync(start.AddHours(2), token, reports, force: true));
        Assert.Equal(new IndexProgress(3, start.AddHours(1), 0), reports[^1]);
    }

    [Fact]
    public async Task LocalSearchReusesTheIndexAndRecoversAfterFailedDeltas()
    {
        using var temp = new TestDirectory();
        var provider = new IndexFixture();
        var index = new IndexedGames(provider, temp.Paths, false);
        var start = DateTimeOffset.FromUnixTimeSeconds(100000);
        var token = TestContext.Current.CancellationToken;
        await index.RefreshAsync(start, token);
        Assert.Equal([(0L, 0u), (0L, 5u)], provider.Calls);
        var restarted = new IndexedGames(provider, temp.Paths, false);
        Assert.Equal(TimeSpan.FromHours(1), await restarted.RefreshAsync(start.AddHours(23), token));
        Assert.Equal(2, provider.Calls.Count);
        Assert.Equal(["Orbit", "Orbit 2"], (await restarted.SearchAsync("ORBIT", false, token)).Select(g => g.Title));
        Assert.Equal("Mañana 100%", Assert.Single(await restarted.SearchAsync("ÑA", true, token)).Title);
        Assert.Single(await restarted.SearchAsync("%", false, token));
        var game = await restarted.DetailsAsync(5, false, token);
        Assert.Equal("https://example.invalid/app/5/", Assert.Single(game!.Stores!).Url.AbsoluteUri);
        var local = new IndexedGames(provider, temp.Paths, true);
        Assert.Empty(await local.SearchAsync("Orbit", false, token));
        provider.Offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => restarted.RefreshAsync(start.AddDays(1), token));
        Assert.Equal("Orbit", (await restarted.DetailsAsync(5, false, token))!.Title);
        provider.Offline = false;
        await restarted.RefreshAsync(start.AddDays(1), token);
        Assert.Equal((99940L, 0u), provider.Calls[^1]);
        Assert.Equal("Orbit Deluxe", (await restarted.DetailsAsync(5, false, token))!.Title);
        Assert.Equal(2, (await restarted.SearchAsync("Orbit", false, token)).Count);
    }

    [Fact]
    public async Task WeeklyFullRefreshRemovesTitlesMissingFromTheProvider()
    {
        using var temp = new TestDirectory();
        var token = TestContext.Current.CancellationToken;
        var provider = new ChangingFixture
        {
            Full = [[new(1, "Orbit"), new(2, "Removed")], [new(3, "Third")]]
        };
        var index = new IndexedGames(provider, temp.Paths, false);
        var start = DateTimeOffset.FromUnixTimeSeconds(100000);
        await index.RefreshAsync(start, token);
        Assert.Equal([(0L, 0u), (0L, 1u)], provider.Calls);
        Assert.Single(await index.SearchAsync("Removed", false, token));
        provider.Delta = [new(20, "Orbit Two")];
        provider.Full = [[new(1, "Orbit"), new(4, "Fourth")], [new(20, "Orbit Two")]];
        await index.RefreshAsync(start.AddDays(1), token);
        Assert.Equal((99940L, 0u), provider.Calls[^1]);
        Assert.Single(await index.SearchAsync("Removed", false, token));
        Assert.Single(await index.SearchAsync("Orbit Two", false, token));
        await index.RefreshAsync(start.AddDays(8), token);
        Assert.Equal([(0L, 0u), (0L, 1u)], provider.Calls[^2..]);
        Assert.Empty(await index.SearchAsync("Removed", false, token));
        Assert.Empty(await index.SearchAsync("Third", false, token));
        Assert.Equal(["Orbit", "Orbit Two"], (await index.SearchAsync("Orbit", false, token)).Select(g => g.Title));
        Assert.Single(await index.SearchAsync("Fourth", false, token));
    }
}
