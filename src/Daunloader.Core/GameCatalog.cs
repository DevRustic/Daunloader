// Describes games, their store links and the weeks covered by the release calendar.
namespace Daunloader.Core;

public sealed record Game(uint AppId, string Title, string Developer, string Genre, string Platforms,
    string Description, DateOnly? ReleaseDate, bool Estimated = false, int? PositivePercent = null,
    string? CoverId = null, long Popularity = 0, IReadOnlyList<StoreLink>? Stores = null)
{
    public Uri? PageUrl { get; init; }
}

public sealed record StoreLink(string Name, Uri Url, string? Identifier = null);

public sealed record ReleaseCoverage(DateOnly First, DateOnly Last)
{
    public bool CoversWeek(DateOnly start) => start >= First && start.AddDays(6) <= Last;

    public static DateOnly WeekStart(DateOnly day, DayOfWeek firstDay) =>
        day.AddDays(-((7 + (int)day.DayOfWeek - (int)firstDay) % 7));
}
