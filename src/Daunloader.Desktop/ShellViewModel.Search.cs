// Fetches suggestions and game details, remembers searches and ignores stale replies.
using System.Globalization;
using Daunloader.Core;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public sealed record SearchChoice(string Title, uint? GameId = null)
{
    public bool IsRecent => GameId == null;
    public string RemoveLabel => $"Remove {Title} from recent searches";
}

public sealed partial class ShellViewModel
{
    private const int RecentLimit = 6;
    private int recentOffset;
    public bool HasNewerSearches => recentOffset > 0;
    public bool HasOlderSearches { get; private set; }
    private readonly SearchSession cache = new(TimeProvider.System);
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

    private void SetSuggestions(IEnumerable<Game> rows) =>
        SetChoices(rows.Take(7).Select(g => new SearchChoice(g.Title, g.AppId)).ToArray());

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

    private void RememberSearch(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 160 || text.Any(char.IsControl) || IsAddress(text)) return;
        try { state.RememberSearch(text); }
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
        cache.Clear();
        DismissSuggestions();
        if (text != null && SearchVisible && !HasQuery) LoadSearchPage(recentOffset);
    }

    public async Task ChooseSearchAsync(SearchChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        DismissSuggestions();
        SetQuery(choice.Title, suggest: false);
        if (choice.GameId is uint id) await DetailsAsync(id, false, choice.Title);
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
        if (games != null) return input.StartsWith(games.IdPrefix + ":", StringComparison.OrdinalIgnoreCase);
        var colon = input.IndexOf(':');
        return colon > 0 && input[(colon + 1)..].Trim().All(char.IsAsciiDigit);
    }

    private GameCard Card(Game game, bool showDate = false) =>
        new(game, ProviderName(games!), games!.CoverUrl(game.CoverId), showDate);

    private async Task SuggestAsync()
    {
        var input = Query?.Trim();
        if (!SearchVisible || games == null || input is not { Length: >= 3 and <= 160 }
            || "https://".StartsWith(input, StringComparison.OrdinalIgnoreCase)
            || "http://".StartsWith(input, StringComparison.OrdinalIgnoreCase)
            || "magnet:".StartsWith(input, StringComparison.OrdinalIgnoreCase)
            || IsAddress(input) || IsId(input) || input.Any(char.IsControl)) return;
        var exact = cache.Recall(input, true);
        SetSuggestions(exact ?? cache.Match(input));
        if (exact != null) return;
        var token = Begin(ref suggestion);
        try
        {
            await Task.Delay(400, token);
            token.ThrowIfCancellationRequested();
            var rows = await games.SearchAsync(input, true, token);
            if (token.IsCancellationRequested) return;
            cache.Remember(input, true, rows);
            SetSuggestions(rows);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Keep any immediate matches. A submitted search reports connectivity or auth errors.
        }
    }

    private async Task LoadPopularAsync()
    {
        if (games == null) return;
        var token = providerLifetime!.Token;
        PopularMessage = "Loading popular games…";
        Notify(nameof(PopularMessage));
        try
        {
            var rows = await games.PopularAsync(token);
            if (token.IsCancellationRequested) return;
            PopularGames = rows.Take(100).Select(g => Card(g)).ToArray();
            PopularMessage = PopularGames.Count == 0 ? "No popular games available." : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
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
                .Select(g => Card(g, true)).ToArray();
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
        if (games == null)
        {
            Report("Install and configure a game provider in Plugins to search for games.");
            return;
        }
        if (IsId(input))
        {
            var steam = input.All(char.IsAsciiDigit) || input.StartsWith("steam:", StringComparison.OrdinalIgnoreCase);
            if (!uint.TryParse(input[(input.IndexOf(':') + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                Report($"Enter a numeric {ProviderName(games)} or Steam ID.");
                return;
            }
            await DetailsAsync(id, steam, input, fromId: true);
            return;
        }
        var token = Begin(ref request);
        Report($"Searching {ProviderName(games)}…");
        try
        {
            var rows = cache.Recall(input, false) ?? await games.SearchAsync(input, false, token);
            if (token.IsCancellationRequested) return;
            cache.Remember(input, false, rows);
            Report(null);
            if (rows.Count > 0) RememberSearch(input);
            ShowList($"Results for “{input}”", rows.Select(item => Card(item)).ToArray(), search: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            Report(ProviderError(ex));
        }
    }

    private async Task DetailsAsync(uint id, bool steam, string? searchText = null, bool fromId = false)
    {
        if (games == null) return;
        DismissSuggestions();
        var token = Begin(ref request);
        Report("Loading game…");
        try
        {
            var game = await games.DetailsAsync(id, steam, token);
            if (token.IsCancellationRequested) return;
            Report(null);
            if (game == null) { ShowList("No matching ID", []); return; }
            if (searchText != null)
            {
                RememberSearch(searchText.Trim());
                if (fromId && sources.Count > 0)
                {
                    ShowList($"Results for “{searchText}”", [Card(game)]);
                    return;
                }
                ResultsHeading = null;
                Results = [];
                searchMatches = null;
            }
            ClearSources();
            SelectedGame = Card(game);
            NotifyDiscovery();
            _ = LoadSourcesAsync(game);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) Report(ProviderError(ex));
        }
    }
}
