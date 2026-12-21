using Daunloader.Core;

namespace Daunloader.Infrastructure;

internal static class TestGames
{
    public static GameCatalog Create(DateOnly week)
    {
        int[] offsets = [-6, -1, 3, -7, 0, 5, -4, 11, 1, -5, 13, 6, -3, 8, 4, -2, 10, 2, 9, 12, 7];
        var titles = new Dictionary<int, string>
        {
            [0] = "Ember Ridge",
            [1] = "Pale Orbit",
            [6] = "Moss & Motor",
            [9] = "Orbit Breaker",
            [11] = "Sunroof Sundays",
            [20] = "Pond Crown"
        };
        return new(offsets.Select((offset, i) => new Game(4000000001u + (uint)i,
            titles.GetValueOrDefault(i, $"Game {i}"), "Developer", "Adventure", "PC", "Details",
            week.AddDays(offset), Estimated: i == 5)), new(week.AddDays(-7), week.AddDays(13)));
    }
}

/// <summary>A ranked metadata snapshot. An ID is local to the supplying catalog and is never a download URL.</summary>
internal sealed class GameCatalog
{
    private readonly Dictionary<uint, Game> byId;
    private readonly Game[] ranked;

    public GameCatalog(IEnumerable<Game> games, ReleaseCoverage? coverage = null)
    {
        ranked = games.ToArray();
        byId = ranked.ToDictionary(game => game.AppId);
        Coverage = coverage;
    }

    public ReleaseCoverage? Coverage { get; }
    public IEnumerable<Game> Popular => ranked.Take(100);
    public IEnumerable<Game> Releases => ranked.Where(game => game.ReleaseDate.HasValue)
        .OrderBy(game => game.ReleaseDate).ThenBy(game => game.Title, StringComparer.OrdinalIgnoreCase);

    public Game? Find(uint id) => byId.GetValueOrDefault(id);

    public IEnumerable<Game> Week(DateOnly start) =>
        Releases.Where(game => game.ReleaseDate >= start && game.ReleaseDate < start.AddDays(7));

    public IEnumerable<Game> Search(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var query = input.Trim();
        if (uint.TryParse(query, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && Find(id) is { } match)
        {
            return [match];
        }

        var key = Normalize(query);
        if (key.Length == 0)
        {
            return [];
        }

        return ranked.Select(game => (Game: game, Title: Normalize(game.Title)))
            .Where(row => row.Title.Contains(key, StringComparison.Ordinal))
            .OrderBy(row => row.Title == key ? 0 : row.Title.StartsWith(key, StringComparison.Ordinal) ? 1 : 2)
            .Select(row => row.Game);
    }

    private static string Normalize(string text) => new string(text.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
}
