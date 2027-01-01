// Keeps recent game matches in memory so repeated searches can reuse them.
using Daunloader.Core;

namespace Daunloader.Desktop;

// UI-thread only. Keep search projections, never full details, tokens or bitmaps.
public sealed class SearchSession(TimeProvider clock)
{
    private sealed record Entry(string Query, bool Suggestions, IReadOnlyList<Game> Games, DateTimeOffset Used);
    private readonly List<Entry> recent = [];
    private void Expire() => recent.RemoveAll(e => clock.GetUtcNow() - e.Used >= TimeSpan.FromMinutes(10));
    public void Clear() => recent.Clear();

    public void Remember(string query, bool suggestions, IReadOnlyList<Game> rows)
    {
        Expire();
        recent.RemoveAll(e => e.Suggestions == suggestions && e.Query.Equals(query, StringComparison.OrdinalIgnoreCase));
        var games = rows.Take(suggestions ? 7 : 50).Select(g => new Game(g.AppId, g.Title, "", g.Genre, "", "",
            g.ReleaseDate, g.Estimated, CoverId: g.CoverId, Stores: g.Stores?.Take(32).ToArray())).ToArray();
        recent.Add(new(query, suggestions, games, clock.GetUtcNow()));
        while (recent.Count > 32 || recent.Sum(e => e.Games.Count) > 256) recent.RemoveAt(0);
    }

    public IReadOnlyList<Game>? Recall(string query, bool suggestions)
    {
        Expire();
        var hit = recent.LastOrDefault(e => (!e.Suggestions || suggestions) && e.Query.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (hit == null) return null;
        recent.Remove(hit);
        recent.Add(hit with { Used = clock.GetUtcNow() });
        return suggestions ? hit.Games.Take(7).ToArray() : hit.Games;
    }

    public Game[] Match(string query)
    {
        Expire();
        return recent.AsEnumerable().Reverse().SelectMany(e => e.Games)
            .Where(g => g.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(g => g.AppId).OrderByDescending(g => g.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .Take(7).ToArray();
    }
}
