// Fetches suggestions and game details, remembers searches and ignores stale replies.
using System.Globalization;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public sealed record SearchChoice(string Title, uint? GameId = null, string? ProviderId = null, string? Label = null)
{
    internal GameCard? Match { get; init; }
    public bool IsRecent => GameId == null;
    public string RemoveLabel => $"Remove {Title} from recent searches";
}

public sealed partial class ShellViewModel
{
    private const int RecentLimit = 6;
    private int recentOffset;
    public bool HasNewerSearches => recentOffset > 0;
    public bool HasOlderSearches { get; private set; }
    private CancellationTokenSource? suggestion, request, calendarRequest;
    private GameCard[] allReleases = [];
    public IReadOnlyList<SearchChoice> Suggestions { get; private set; } = [];
    public bool HasSuggestions => Suggestions.Count > 0 && SearchVisible;
    public bool ShowingRecentSearches => HasSuggestions && Suggestions[0].IsRecent;
    public string? CalendarMessage { get; private set; }
    public string? PopularMessage { get; private set; }

    private static void Cancel(ref CancellationTokenSource? current)
    {
        current?.Cancel();
        current?.Dispose();
        current = null;
    }

    private CancellationToken Begin(ref CancellationTokenSource? current)
    {
        Cancel(ref current);
        current = CancellationTokenSource.CreateLinkedTokenSource(providerLifetime!.Token);
        return current.Token;
    }

    private void SetChoices(IReadOnlyList<SearchChoice> choices)
    {
        Suggestions = choices;
        Notify(nameof(Suggestions), nameof(HasSuggestions), nameof(ShowingRecentSearches));
    }

    private void SetSuggestions(IEnumerable<GameCard> rows) =>
        SetChoices(Combine(rows).Take(7).Select(g => new SearchChoice(g.Game.Title, g.Game.AppId, g.ProviderId,
            metadata.Count > 1 ? g.Provider : null)
        { Match = g }).ToArray());

    public void ShowRecentSearches()
    {
        if (SearchVisible && !HasQuery && !ShowingRecentSearches)
            LoadSearchPage(0);
    }

    internal void PageSearches(bool older)
    {
        if (ShowingRecentSearches && (older ? HasOlderSearches : HasNewerSearches))
            LoadSearchPage(recentOffset + (older ? RecentLimit : -RecentLimit));
    }

    private void LoadSearchPage(int offset)
    {
        try
        {
            var titles = state.RecentSearches(offset, RecentLimit + 1);
            if (titles.Count == 0 && offset > 0)
            {
                offset -= RecentLimit;
                titles = state.RecentSearches(offset, RecentLimit + 1);
            }
            recentOffset = offset;
            HasOlderSearches = titles.Count > RecentLimit;
            SetChoices(titles.Take(RecentLimit).Select(text => new SearchChoice(text)).ToArray());
            Notify(nameof(HasOlderSearches), nameof(HasNewerSearches));
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { Report("Could not read recent searches."); }
    }

    private void RememberSearch(string text, string? linkedTitle = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 160 || text.Any(char.IsControl) || IsAddress(text)) return;
        try { state.RememberSearch(text, linkedTitle); }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            Report("Could not save recent searches. Check free space.");
        }
    }

    public void ForgetSearch(string? text)
    {
        try { state.ForgetSearch(text); }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            Report("Could not clear recent searches.");
            return;
        }
        caches.Clear();
        DismissSuggestions();
        if (text != null && SearchVisible && !HasQuery) LoadSearchPage(recentOffset);
    }

    public async Task ChooseSearchAsync(SearchChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        DismissSuggestions();
        SetQuery(choice.Title, suggest: false);
        if (choice.GameId is uint id) await DetailsAsync(id, false, choice.Title, owner: choice.ProviderId, selected: choice.Match);
        else await SubmitAsync();
    }

    public void DismissSuggestions()
    {
        Cancel(ref suggestion);
        if (Suggestions.Count > 0) SetChoices([]);
    }

    private static bool IsAddress(string text) => text.Contains("://", StringComparison.Ordinal)
        || text.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
        || text.Contains('\\') || text.StartsWith('/') || text.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
        || TorrentTarget.Recognizes(text);

    private bool IsId(string input)
    {
        if (input.All(char.IsAsciiDigit) || input.StartsWith("steam:", StringComparison.OrdinalIgnoreCase)) return true;
        if (metadata.Any(p => input.StartsWith(p.IdPrefix + ":", StringComparison.OrdinalIgnoreCase))) return true;
        var colon = input.IndexOf(':');
        return colon > 0 && input[..colon].All(char.IsAsciiLetterOrDigit) && input[(colon + 1)..] is { Length: > 0 } suffix
            && suffix.All(char.IsAsciiDigit);
    }

    private async Task SuggestAsync()
    {
        var input = Query?.Trim();
        if (!SearchVisible || metadata.Count == 0 || input is not { Length: >= 3 and <= 160 }
            || "https://".StartsWith(input, StringComparison.OrdinalIgnoreCase)
            || "http://".StartsWith(input, StringComparison.OrdinalIgnoreCase)
            || "magnet:".StartsWith(input, StringComparison.OrdinalIgnoreCase)
            || IsAddress(input) || IsId(input) || input.Any(char.IsControl)) return;
        var complete = true;
        var immediate = new List<GameCard>();
        foreach (var provider in metadata)
        {
            var cache = CacheFor(provider);
            var exact = cache.Recall(input, true);
            complete &= exact != null;
            immediate.AddRange((exact ?? cache.Match(input)).Select(g => Card(provider, g)));
        }
        SetSuggestions(immediate);
        if (complete) return;
        var token = Begin(ref suggestion);
        try
        {
            await Task.Delay(400, token);
            token.ThrowIfCancellationRequested();
            var replies = await Task.WhenAll(metadata.Select(p => LookupAsync(p, input, true, token)));
            if (token.IsCancellationRequested) return;
            SetSuggestions(replies.SelectMany(r => r.Cards));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Keep any immediate matches. A submitted search reports connectivity or auth errors.
        }
    }

    private async Task LoadPopularAsync()
    {
        var current = games;
        if (current == null) return;
        var token = providerLifetime!.Token;
        PopularMessage = "Loading popular games…";
        Notify(nameof(PopularMessage));
        try
        {
            var rows = await current.PopularAsync(token);
            if (token.IsCancellationRequested || games != current) return;
            PopularGames = rows.Take(100).Select(g => Card(current, g)).ToArray();
            PopularMessage = PopularGames.Count == 0 ? "No popular games available." : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested || games != current) return;
            PopularMessage = ProviderError(ex);
        }
        Notify(nameof(PreviewGames), nameof(PopularGames), nameof(PopularMessage));
    }

    private async Task SetCalendarAsync(DateOnly start)
    {
        var token = Begin(ref calendarRequest);
        calendarStart = start;
        WeekGames = [];
        allReleases = [];
        CalendarMessage = "Loading releases…";
        Notify(nameof(WeekLabel), nameof(HasPrevious), nameof(HasNext), nameof(AtToday), nameof(CalendarVisible), nameof(WeekGames), nameof(CalendarMessage));
        if (games == null) return;
        try
        {
            var rows = await games.WeekAsync(start, token);
            if (token.IsCancellationRequested) return;
            allReleases = rows.Where(g => g.ReleaseDate >= start && g.ReleaseDate < start.AddDays(7)).DistinctBy(g => g.AppId)
                .OrderBy(g => g.ReleaseDate).ThenByDescending(g => g.Popularity).ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                .Select(g => Card(games, g, true)).ToArray();
            WeekGames = allReleases.OrderByDescending(g => g.Game.Popularity).Take(7).OrderBy(g => g.Game.ReleaseDate).ToArray();
            CalendarMessage = WeekGames.Count == 0 ? "No releases this week." : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            CalendarMessage = ProviderError(ex);
        }
        Notify(nameof(WeekGames), nameof(CalendarMessage));
    }

    private static string ProviderError(Exception error) => error switch
    {
        PluginFailureException failure => failure.Message,
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "Too many requests. Try again shortly.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
            "Check your credentials in Plugins.",
        _ => "Game search unavailable. Check your connection and plugin settings."
    };

    public async Task SubmitAsync()
    {
        DismissSuggestions();
        var input = Query?.Trim();
        if (!SearchVisible || string.IsNullOrWhiteSpace(input)) return;
        if (IsAddress(input)) { Report("No request was sent. Check the link or path."); return; }
        if (input.Length > 160 || input.Any(char.IsControl)) { Report("Enter a title up to 160 characters."); return; }
        if (IsId(input))
        {
            var steam = input.All(char.IsAsciiDigit) || input.StartsWith("steam:", StringComparison.OrdinalIgnoreCase);
            if (!uint.TryParse(input[(input.IndexOf(':') + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
            {
                Report("Enter a positive numeric game ID.");
                return;
            }
            await DetailsAsync(id, steam, input, fromId: true);
            return;
        }

        var token = Begin(ref request);
        if (metadata.Count != 0)
        {
            Report("Searching game catalogs…");
            if (HasSources)
            {
                ShowList($"Results for “{input}”", [], search: true);
                OfferTitle(input, null, []);
            }
        }
        var replies = await Task.WhenAll(metadata.Select(p => LookupAsync(p, input, false, token)));
        if (token.IsCancellationRequested) return;
        Report(null);
        var matches = Combine(replies.SelectMany(r => r.Cards))
            .OrderByDescending(card => card.Game.Title.Equals(input, StringComparison.OrdinalIgnoreCase)).Take(100).ToArray();
        if (matches.Length != 0) RememberSearch(input);
        ShowList($"Results for “{input}”", matches, search: true);
        OfferTitle(input, null, replies);
    }

    private async Task<Lookup> DetailsForAsync(IGameProvider provider, uint id, bool steam, CancellationToken token)
    {
        try
        {
            var row = await provider.DetailsAsync(id, steam, token);
            return new(row == null ? [] : [Card(provider, row)]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new([], $"{ProviderName(provider)}: {ProviderError(ex)}");
        }
    }

    private async Task DetailsAsync(uint id, bool steam, string? searchText = null, bool fromId = false,
        string? owner = null, GameCard? selected = null)
    {
        DismissSuggestions();
        var token = Begin(ref request);
        Report("Loading game…");
        var candidates = owner != null ? metadata.Where(p => p.Id == owner)
            : !fromId ? metadata.Take(1)
            : steam ? metadata.Where(p => p is not IndexedGames || p.IdPrefix.Equals("steam", StringComparison.OrdinalIgnoreCase))
            : metadata.Where(p => searchText!.StartsWith(p.IdPrefix + ":", StringComparison.OrdinalIgnoreCase));
        var calls = candidates.Select(p => DetailsForAsync(p, id, steam, token)).ToList();
        if (selected != null)
            foreach (var (provider, linkedId) in selected.Linked.Distinct())
                if (provider != owner && metadata.FirstOrDefault(p => p.Id == provider) is { } linked)
                    calls.Add(DetailsForAsync(linked, linkedId, false, token));
        var replies = await Task.WhenAll(calls);
        if (token.IsCancellationRequested) return;
        Report(null);
        var found = replies.SelectMany(r => r.Cards).ToArray();
        if (found.Length == 0)
        {
            if (fromId)
            {
                ShowList($"Results for “{searchText}”", []);
                if (steam) OfferTitle(null, id, replies);
                else SetLookupMessage(replies, "No match for this ID. Try searching by title.");
                return;
            }
            var title = selected?.Game.Title ?? searchText;
            if (title != null)
            {
                ShowList($"Results for “{title}”", []);
                OfferTitle(title, null, replies);
            }
            return;
        }
        var card = Combine(found)[0];
        if (selected?.Game.Stores is { Count: > 0 } stores)
            card = card with
            {
                Game = card.Game with
                {
                    Stores = (card.Game.Stores ?? []).Concat(stores)
                .DistinctBy(link => (link.Name, link.Identifier)).ToArray()
                }
            };
        if (searchText != null)
        {
            RememberSearch(searchText.Trim());
            if (fromId && HasSources)
            {
                ShowList($"Results for “{searchText}”", [card]);
                return;
            }
            ResultsHeading = null;
            Results = [];
            searchMatches = null;
            ResetTitleSearch();
        }
        SelectGame(card);
    }

    private void SelectGame(GameCard card)
    {
        ClearSources();
        SelectedGame = card;
        NotifyDiscovery();
        _ = LoadSourcesAsync(card);
    }
}
