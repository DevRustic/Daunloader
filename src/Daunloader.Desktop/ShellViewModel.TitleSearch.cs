// A missing catalog entry can still be opened by title after an explicit choice.
using System.Globalization;
using Daunloader.Core;

namespace Daunloader.Desktop;

public sealed partial class ShellViewModel
{
    private uint? pendingSteamId;
    private string? manualTitle;
    public string? LookupMessage { get; private set; }
    public bool NeedsTitle => pendingSteamId.HasValue;
    public bool OfferSourceSearch => HasSources && manualTitle != null;
    public bool NeedsSourcePlugin => !HasSources && NoResults && manualTitle != null;
    public string TitleAction => NeedsTitle ? "Search sources" : $"Search sources for “{ManualTitle}”";
    public string? ManualTitle
    {
        get => manualTitle;
        set
        {
            if (manualTitle == value) return;
            manualTitle = value;
            Notify(nameof(ManualTitle), nameof(CanSearchTitle), nameof(TitleAction));
        }
    }

    public bool CanSearchTitle => OfferSourceSearch && ManualTitle?.Trim() is { Length: > 0 and <= 160 } title
        && !IsAddress(title) && !title.Any(char.IsControl);

    private void ResetTitleSearch()
    {
        pendingSteamId = null;
        manualTitle = null;
        LookupMessage = null;
        NotifyTitleSearch();
    }

    private void NotifyTitleSearch() => Notify(nameof(LookupMessage), nameof(ManualTitle), nameof(TitleAction),
        nameof(NeedsTitle), nameof(CanSearchTitle), nameof(OfferSourceSearch), nameof(NeedsSourcePlugin));

    private void SetLookupMessage(Lookup[] replies, string? empty)
    {
        var errors = replies.Select(r => r.Error).OfType<string>().ToArray();
        LookupMessage = errors.Length == 0 ? empty : string.Join(" · ", errors);
        Notify(nameof(LookupMessage));
    }

    private void OfferTitle(string? title, uint? steamId, Lookup[] replies)
    {
        pendingSteamId = steamId;
        manualTitle = title;
        if (steamId.HasValue)
        {
            manualTitle = "";
            try { manualTitle = state.RecallTitle(SteamQuery) ?? ""; }
            catch (Microsoft.Data.Sqlite.SqliteException) { Report("Could not read saved titles."); }
        }
        var message = steamId.HasValue ? "No catalog match for this Steam App ID."
            : metadata.Count == 0 || replies.Length == 0 ? null
            : NoResults ? "No matching games in your catalogs." : null;
        SetLookupMessage(replies, message);
        NotifyTitleSearch();
    }

    private string SteamQuery => "steam:" + pendingSteamId.GetValueOrDefault().ToString(CultureInfo.InvariantCulture);

    public void SearchTitle()
    {
        if (!ShowingResults || !CanSearchTitle) return;
        Cancel(ref request);
        Report(null);
        var title = ManualTitle!.Trim();
        IReadOnlyList<StoreLink> stores = [];
        if (pendingSteamId is uint id)
        {
            var number = id.ToString(CultureInfo.InvariantCulture);
            stores = [new("Steam", new Uri($"https://store.steampowered.com/app/{number}/"), number)];
            RememberSearch(SteamQuery, title);
        }
        else RememberSearch(title);

        var game = new Game(0, title, "", "", "", "", null, Stores: stores);
        SelectGame(new GameCard(game, "", null) { Compact = true });
    }
}
