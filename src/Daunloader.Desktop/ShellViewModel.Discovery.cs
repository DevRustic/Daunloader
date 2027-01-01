// Tracks game cards, sorted results, the selected game and the current calendar week.
using System.Globalization;
using Daunloader.Core;

namespace Daunloader.Desktop;

public sealed record GameCard(Game Game, string Provider, Uri? Artwork, bool ShowDate = false)
{
    public string? ProviderId { get; init; }
    internal IReadOnlyList<(string Provider, uint Id)> Linked { get; init; } = [];
    internal string? RatingProvider { get; init; }
    public bool Compact { get; init; }
    public bool HasPage => Game.PageUrl is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 };
    public bool HasStores => Game.Stores is { Count: > 0 };
    public string Id => Game.AppId.ToString(CultureInfo.InvariantCulture);
    public string Release => Game.ReleaseDate is { } date
        ? $"{date:MMM d, yyyy}{(Game.Estimated ? " (estimated)" : "")}" : "Unannounced";
    public string Weekday => $"{Game.ReleaseDate:ddd d}";
    public bool IsToday => Game.ReleaseDate == DateOnly.FromDateTime(DateTime.Today);
    public string CalendarTip => $"{Game.Title} · {Release}";
    public string ShortDate => $"{Game.ReleaseDate:MMM d}{(Game.Estimated ? " · est." : "")}";
    public string? Rating => Game.PositivePercent is int score ? $"{score}/100 on {RatingProvider ?? Provider}" : null;
    public string IdLabel => $"{Provider} ID";
    public string Identifier => $"{IdLabel}  {Id}";
}

public sealed partial class ShellViewModel
{
    private DateOnly catalogDay;
    private DateOnly currentWeek;
    private DateOnly calendarStart;
    private int columns = 5;

    public bool ShowPopular
    {
        get => preferences.ShowPopular;
        set => Update(preferences with { ShowPopular = value });
    }

    public bool ShowCalendar
    {
        get => preferences.ShowCalendar;
        set => Update(preferences with { ShowCalendar = value });
    }

    public bool PopularVisible => ShowPopular && games != null;
    public bool CalendarVisible => ShowCalendar && HasProvider;
    public int Columns => columns;
    public IReadOnlyList<GameCard> PopularGames { get; private set; } = [];
    public IEnumerable<GameCard> PreviewGames => PopularGames.Take(columns * 2);
    public IReadOnlyList<GameCard> WeekGames { get; private set; } = [];
    public string WeekLabel
    {
        get
        {
            var end = calendarStart.AddDays(6);
            if (calendarStart.Year != end.Year)
            {
                return $"{calendarStart:MMM d, yyyy} - {end:MMM d, yyyy}";
            }

            return calendarStart.Month == end.Month
                ? $"{calendarStart:MMM d} - {end:d, yyyy}"
                : $"{calendarStart:MMM d} - {end:MMM d, yyyy}";
        }
    }
    public bool HasPrevious => HasProvider && calendarStart.DayNumber >= 7;
    public bool HasNext => HasProvider && calendarStart.DayNumber < DateOnly.MaxValue.DayNumber - 14;
    public bool AtToday => calendarStart == currentWeek;

    public GameCard? SelectedGame { get; private set; }
    public string? ResultsHeading { get; private set; }
    public IReadOnlyList<GameCard> Results { get; private set; } = [];
    private IReadOnlyList<GameCard>? searchMatches;
    public bool CanSort => ShowingResults && searchMatches?.Count > 1;
    public IReadOnlyList<string> SearchOrderLabels { get; } = ["Relevance", "Title A-Z", "Newest first", "Oldest first"];
    public int SearchOrderIndex
    {
        get => (int)preferences.SearchOrder;
        set
        {
            if (!Enum.IsDefined((SearchOrder)value) || value == SearchOrderIndex)
            {
                return;
            }

            Update(preferences with { SearchOrder = (SearchOrder)value });
            if (searchMatches != null)
            {
                Results = SortMatches(searchMatches);
                Notify(nameof(Results));
            }
        }
    }

    private IReadOnlyList<GameCard> SortMatches(IReadOnlyList<GameCard> matches) => preferences.SearchOrder switch
    {
        SearchOrder.Title => matches.OrderBy(item => item.Game.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(),
        SearchOrder.Newest => matches.OrderByDescending(item => item.Game.ReleaseDate).ToArray(),
        SearchOrder.Oldest => matches.OrderBy(item => item.Game.ReleaseDate ?? DateOnly.MaxValue).ToArray(),
        _ => matches
    };

    public bool NoResults => Results.Count == 0;
    public bool Browsing => SelectedGame != null || ResultsHeading != null;
    public bool ShowHome => Dashboard && !Browsing;
    public bool ShowQueue => Downloads && !Browsing;
    public bool ShowingResults => ResultsHeading != null && SelectedGame == null;
    public bool ShowingGame => SelectedGame != null;
    public bool HasDescription => !string.IsNullOrWhiteSpace(SelectedGame?.Game.Description);
    public bool ShowingGrid { get; private set; }
    public string BackLabel => SelectedGame != null && ResultsHeading != null ? "Back to list"
        : Downloads ? "Back to downloads" : "Back to dashboard";

    public void SetColumns(int value)
    {
        if (columns != value)
        {
            columns = value;
            Notify(nameof(Columns), nameof(PreviewGames));
        }
    }

    private void LoadGames(DateOnly today)
    {
        catalogDay = today;
        var week = ReleaseCoverage.WeekStart(today, CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek);
        currentWeek = week;
        PopularGames = [];
        Notify(nameof(PreviewGames), nameof(PopularGames));
        _ = LoadPopularAsync();
        _ = SetCalendarAsync(week);
    }

    public void RefreshDay(DateOnly today)
    {
        if (catalogDay != today && !Browsing)
        {
            LoadGames(today);
        }
    }

    public Task ChangeWeekAsync(int direction) =>
        SetCalendarAsync(direction == 0 ? currentWeek : calendarStart.AddDays(7 * direction));

    public void ViewPopular() => ShowList("Popular games", PopularGames, grid: true);
    public void ViewReleases() => ShowList("Release calendar · " + WeekLabel, allReleases, grid: true);

    private void ShowList(string heading, IReadOnlyList<GameCard> results, bool grid = false, bool search = false)
    {
        ResetTitleSearch();
        ClearSources();
        SelectedGame = null;
        ResultsHeading = heading;
        searchMatches = search ? results : null;
        Results = search ? SortMatches(results) : results;
        ShowingGrid = grid;
        NotifyDiscovery();
    }

    public void OpenGame(GameCard game)
    {
        ArgumentNullException.ThrowIfNull(game);
        _ = DetailsAsync(game.Game.AppId, false, owner: game.ProviderId, selected: game);
    }

    public void GoBack()
    {
        Cancel(ref request);
        if (SelectedGame == null)
        {
            CloseDiscovery();
            return;
        }

        ClearSources();
        SelectedGame = null;
        NotifyDiscovery();
    }

    private void CloseDiscovery()
    {
        ResetTitleSearch();
        Cancel(ref request);
        ClearSources();
        DismissSuggestions();
        SelectedGame = null;
        searchMatches = null;
        ResultsHeading = null;
        Results = [];
        NotifyDiscovery();
    }

    private void NotifyDiscovery() => Notify(nameof(CanSort), nameof(Browsing), nameof(ShowHome), nameof(ShowQueue), nameof(ShowingResults),
        nameof(ShowingGame), nameof(HasDescription), nameof(CatalogCaption),
        nameof(ShowingGrid), nameof(BackLabel), nameof(SelectedGame), nameof(ResultsHeading), nameof(Results), nameof(NoResults));
}
