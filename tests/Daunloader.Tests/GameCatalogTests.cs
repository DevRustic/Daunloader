using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class GameCatalogTests
{
    private static readonly DateOnly Today = new(2026, 12, 31);

    [Fact]
    public void SearchRanksExactThenPrefixAndHandlesLocalIdsAndPunctuation()
    {
        var catalog = TestGames.Create(Today);
        Assert.Equal(21, catalog.Popular.Count());
        Assert.Equal("Ember Ridge", Assert.Single(catalog.Search(" 4000000001 ")).Title);
        Assert.Equal("Moss & Motor", Assert.Single(catalog.Search(" MoSS-motor ")).Title);
        Assert.Equal(["Orbit Breaker", "Pale Orbit"], catalog.Search("orbit").Select(g => g.Title));
        Assert.Empty(catalog.Search("..."));
        Assert.Empty(catalog.Search("9999999999999"));
        var game = catalog.Popular.First();
        var ranked = new GameCatalog([game, game with { AppId = 10, Title = "Ember" }]);
        Assert.Equal(10u, ranked.Search("ember").First().AppId);
        Assert.Throws<ArgumentException>(() => new GameCatalog([game, game]));
    }

    [Fact]
    public void CalendarUsesHalfOpenWeeksAndOnlyCompleteCoveredWindows()
    {
        var catalog = TestGames.Create(Today);
        Assert.Equal(21, catalog.Releases.Select(game => game.ReleaseDate).Distinct().Count());
        Assert.Equal(7, catalog.Week(Today.AddDays(-7)).Count());
        Assert.Equal(7, catalog.Week(Today.AddDays(7)).Count());
        var week = catalog.Week(Today).ToArray();
        Assert.Equal(Today, week.First().ReleaseDate);
        Assert.Equal(Today.AddDays(6), week.Last().ReleaseDate);
        Assert.Contains(week, game => game.Estimated && game.PositivePercent is null);
        Assert.DoesNotContain(week, game => catalog.Week(Today.AddDays(7)).Contains(game));
        Assert.True(catalog.Coverage!.CoversWeek(Today.AddDays(-7)));
        Assert.True(catalog.Coverage.CoversWeek(Today.AddDays(7)));
        Assert.False(catalog.Coverage.CoversWeek(Today.AddDays(8)));
        Assert.False(catalog.Coverage.CoversWeek(Today.AddDays(-8)));
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, 28)]
    [InlineData(DayOfWeek.Sunday, 27)]
    [InlineData(DayOfWeek.Thursday, 31)]
    public void WeeksFollowTheLocalFirstDayAcrossNewYear(DayOfWeek firstDay, int decemberDay)
    {
        var start = ReleaseCoverage.WeekStart(Today, firstDay);
        Assert.Equal(new DateOnly(2026, 12, decemberDay), start);
        Assert.Equal(start, ReleaseCoverage.WeekStart(start.AddDays(6), firstDay));
        Assert.Equal(start.AddDays(7), ReleaseCoverage.WeekStart(start.AddDays(7), firstDay));
    }

    [Fact]
    public void MissingDatesNeverBecomeReleasesAndPopularityIsBounded()
    {
        var game = TestGames.Create(Today).Popular.First();
        var catalog = new GameCatalog(Enumerable.Range(1, 105).Select(i => game with { AppId = (uint)i, ReleaseDate = null }));
        Assert.Equal(100, catalog.Popular.Count());
        Assert.Null(catalog.Coverage);
        Assert.Empty(catalog.Releases);
        Assert.NotNull(catalog.Find(105));
    }

    [Fact]
    public void ExistingProfilesGetDashboardDefaultsAndPersistIndividualChoices()
    {
        using var temp = new TestDirectory();
        File.WriteAllText(temp.Paths.Preferences, """{"ShowActivity":false}""");
        var store = new JsonPreferences(temp.Paths);
        var original = store.Read();
        Assert.True(original.ShowPopular && original.ShowCalendar);
        Assert.False(original.ShowActivity);
        var updated = original with { ShowCalendar = false };
        store.Save(updated);
        Assert.Equal(updated, new JsonPreferences(temp.Paths).Read());
    }
}
