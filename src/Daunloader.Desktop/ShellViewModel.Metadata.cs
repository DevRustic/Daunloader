// Orders metadata providers and combines only games with a shared store identity.
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public sealed record MetadataRow(string Id, string Label)
{
    public string MoveLabel => $"Move {Label}";
}

public sealed partial class ShellViewModel
{
    private readonly Dictionary<string, SearchSession> caches = [];
    private readonly Dictionary<string, CatalogSync> syncs = [];
    public IReadOnlyList<MetadataRow> MetadataRows { get; private set; } = [];
    public bool CanOrderMetadata => MetadataRows.Count > 1;
    public string? IndexStatus => string.Join(" · ", syncs.Values.Select(s => s.Summary).OfType<string>()) is { Length: > 0 } text ? text : null;

    private SearchSession CacheFor(IGameProvider provider)
    {
        if (!caches.TryGetValue(provider.Id, out var cache))
            caches[provider.Id] = cache = new(TimeProvider.System);
        return cache;
    }

    private void OrderMetadata()
    {
        var saved = (preferences.MetadataOrder ?? []).Distinct().Index().ToDictionary(p => p.Item, p => p.Index);
        var ordered = metadata.OrderBy(p => saved.GetValueOrDefault(p.Id, int.MaxValue))
            .ThenBy(p => p is IndexedGames).ToArray();
        metadata.Clear();
        metadata.AddRange(ordered);
        MetadataRows = ordered.Select(p => new MetadataRow(p.Id, ProviderName(p))).ToArray();
        Notify(nameof(MetadataRows), nameof(CanOrderMetadata), nameof(CatalogCaption), nameof(IndexStatus));
        LoadGames(DateOnly.FromDateTime(DateTime.Today));
    }

    public void MoveMetadata(MetadataRow row, int direction)
    {
        var items = MetadataRows.ToList();
        var from = items.IndexOf(row);
        var to = from + direction;
        if (from < 0 || to == from || to < 0 || to >= items.Count) return;
        items.RemoveAt(from);
        items.Insert(to, row);
        Update(preferences with
        {
            MetadataOrder = items.Select(item => item.Id)
            .Concat(preferences.MetadataOrder ?? []).Distinct().Take(128).ToArray()
        });
    }

    private async Task SyncIndexAsync(IndexedGames index, CancellationToken token)
    {
        var sync = new CatalogSync(ProviderName(index));
        syncs[index.Id] = sync;
        var progress = new Progress<IndexProgress>(value =>
        {
            if (token.IsCancellationRequested) return;
            sync.Report(value);
            Notify(nameof(IndexStatus));
        });
        var initial = true;
        while (!token.IsCancellationRequested)
        {
            var delay = TimeSpan.FromHours(1);
            string? error = null;
            caches.Remove(index.Id);
            Notify(nameof(IndexStatus));
            try
            {
                delay = await Task.Run(() => index.RefreshAsync(DateTimeOffset.UtcNow, token, progress, force: !initial), token);
                if (token.IsCancellationRequested) return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (token.IsCancellationRequested) return;
                error = ProviderError(ex);
            }
            initial = false;
            var next = sync.WaitAsync(delay, error, token);
            Notify(nameof(IndexStatus));
            try { await next; }
            catch (OperationCanceledException) { return; }
        }
    }

    private GameCard Card(IGameProvider owner, Game game, bool showDate = false) =>
        new(game, ProviderName(owner), owner.CoverUrl(game.CoverId), showDate)
        {
            ProviderId = owner.Id,
            Compact = owner is IndexedGames
        };

    private sealed record Lookup(GameCard[] Cards, string? Error = null);

    private async Task<Lookup> LookupAsync(IGameProvider provider, string input, bool suggestions, CancellationToken token)
    {
        try
        {
            var cache = CacheFor(provider);
            var rows = cache.Recall(input, suggestions);
            if (rows == null)
            {
                rows = await provider.SearchAsync(input, suggestions, token);
                token.ThrowIfCancellationRequested();
                if (provider is not IndexedGames || syncs.GetValueOrDefault(provider.Id)?.Busy != true)
                    cache.Remember(input, suggestions, rows);
            }
            return new(rows.Take(suggestions ? 7 : 50).Select(g => Card(provider, g)).ToArray());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new([], $"{ProviderName(provider)}: {ProviderError(ex)}");
        }
    }

    private static GameCard[] Combine(IEnumerable<GameCard> cards)
    {
        var results = new List<GameCard>();
        var seen = new Dictionary<StoreIdentity, int>();
        foreach (var card in cards)
        {
            var keys = (card.Game.Stores ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Identifier))
                .Select(s => new StoreIdentity(s.Name.ToUpperInvariant(), s.Identifier!)).ToArray();
            var index = keys.Select(k => seen.GetValueOrDefault(k, -1)).FirstOrDefault(i => i >= 0, -1);
            if (index == -1)
            {
                index = results.Count;
                results.Add(card);
            }
            else
            {
                var first = results[index];
                var other = card.Game;
                var game = first.Game;
                var links = (game.Stores ?? []).Concat(other.Stores ?? []).DistinctBy(s => (s.Name, s.Identifier)).ToArray();
                // Respect priority, but fill gaps in a store-only record from its confirmed match.
                results[index] = first with
                {
                    Linked = [.. first.Linked, (card.ProviderId!, other.AppId)],
                    Compact = first.Compact && card.Compact,
                    Artwork = first.Artwork ?? card.Artwork,
                    RatingProvider = game.PositivePercent.HasValue ? first.RatingProvider : card.Provider,
                    Game = game with
                    {
                        Stores = links,
                        Description = Prefer(game.Description, other.Description),
                        Developer = Prefer(game.Developer, other.Developer),
                        Genre = Prefer(game.Genre, other.Genre),
                        Platforms = Prefer(game.Platforms, other.Platforms),
                        ReleaseDate = game.ReleaseDate ?? other.ReleaseDate,
                        Estimated = game.ReleaseDate == null ? other.Estimated : game.Estimated,
                        PositivePercent = game.PositivePercent ?? other.PositivePercent
                    }
                };
            }
            foreach (var key in keys) seen.TryAdd(key, index);
        }
        return [.. results];

        static string Prefer(string text, string fallback) => string.IsNullOrWhiteSpace(text) ? fallback : text;
    }
}
