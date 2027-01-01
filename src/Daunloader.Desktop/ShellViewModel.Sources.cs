// Queries sources when a game opens and ranks matching listings by user preference.
using System.Security.Cryptography;
using System.Text;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public sealed record SourceRow(string PluginId, SourceInfo Info, string? Icon)
{
    // Preferences can be exported. Keep account labels in plugin settings only.
    public string Key { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PluginId + "\n" + Info.Key)));
    public string MoveLabel => $"Move {Info.Label}";
}

public sealed record SourceListing(string Title, string? Detail, IReadOnlyList<SourceOption> Options)
{
    private static bool ValidTarget(Uri? target, SourceAction action)
    {
        if (target is not { IsAbsoluteUri: true } || target.AbsoluteUri.Length > 16384) return false;
        return action switch
        {
            SourceAction.Magnet => target.Scheme == "magnet" && TorrentTarget.Parse(target.OriginalString) is { IsMagnet: true },
            SourceAction.Page or SourceAction.Files or SourceAction.ImportListing or SourceAction.Workflow =>
                target is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Host.Length: > 0 },
            SourceAction.Download => DownloadScheduler.IsDirectLink(target),
            _ => false
        };
    }

    internal static bool ValidOption(SourceOption? option, IDownloadSource provider)
    {
        if (option == null || option.Label is not { Length: > 0 and <= 60 } || option.Label.Any(char.IsControl)
            || !ValidTarget(option.Target, option.Action)) return false;
        if (option.FileHost is { } host && (option.Action != SourceAction.Files || host.Length > 253 ||
            Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.') || provider.Capability<IFileListReader>() == null))
            return false;
        return option.Action switch
        {
            SourceAction.Workflow => WorkflowRules.Key(option.ActionId) && provider.Capability<ISourceWorkflow>() != null,
            SourceAction.Files => provider is IPackageSource,
            SourceAction.ImportListing => provider.Capability<IListingImporter>() != null,
            _ => true
        };
    }

    internal static SourceListing? From(SourceResult result, IDownloadSource provider)
    {
        if (string.IsNullOrWhiteSpace(result.Title) || result.Title.Length > 500 || result.Title.Any(char.IsControl) ||
            result.Detail is { Length: > 250 } || result.Detail?.Any(char.IsControl) == true ||
            !ValidTarget(result.Target, result.Action)) return null;
        var choices = result.Alternatives.Where(o => ValidOption(o, provider) &&
                (o.Target.AbsoluteUri != result.Target.AbsoluteUri || o.Action != result.Action || o.ActionId != result.ActionId))
            .DistinctBy(o => (o.Action, o.Target.AbsoluteUri, o.FileHost, o.ActionId)).Take(40).ToList();
        var listing = result.Action == SourceAction.Page && choices.Count > 0;
        var label = result.Action switch
        {
            SourceAction.Page when listing => "Open listing",
            SourceAction.Page => "Open in browser",
            SourceAction.Magnet => "Open magnet",
            SourceAction.Workflow => "Choose options…",
            _ => "Download…"
        };
        var import = choices.FindIndex(o => o.Action == SourceAction.ImportListing);
        var position = !listing ? 0 : import < 0 ? choices.Count : import;
        var primary = new SourceOption(label, result.Target, result.Action) { ActionId = result.ActionId };
        if (!ValidOption(primary, provider)) return null;
        choices.Insert(position, primary);
        return new(result.Title, result.Detail, choices);
    }
}

public sealed record SourceButton(SourceRow Source, IReadOnlyList<SourceListing> Listings, bool Preferred)
{
    internal string TitleFor(SourceOption option) => Listings.First(l => l.Options.Any(o => ReferenceEquals(o, option))).Title;
    public bool HasOptions => Listings.Count > 1 || Listings.Count == 1 && Listings[0].Options.Count > 1;
    public string Hint => Listings.Count > 1 ? $"{Listings.Count} matches" : Listings[0].Title;
}

public sealed partial class ShellViewModel
{
    private readonly List<IDownloadSource> sources = [];
    private readonly IReadOnlyList<IDownloadSource> injectedSources;
    private CancellationTokenSource? sourceRequest;
    public IReadOnlyList<SourceRow> SourceRows { get; private set; } = [];
    public IReadOnlyList<SourceButton> SourceButtons { get; private set; } = [];
    public bool HasSources => SourceRows.Count > 0;
    public bool CheckingSources { get; private set; }
    public string? SourceStatus { get; private set; }
    public IReadOnlyList<int> SourceLimits { get; } = Enumerable.Range(1, Preferences.MaximumSources).ToArray();
    public int SourceLimitIndex
    {
        get => preferences.SourceLimit - 1;
        set
        {
            if (value >= 0 && value < SourceLimits.Count && value != SourceLimitIndex)
                Update(preferences with { SourceLimit = value + 1 });
        }
    }

    private void LoadSourceOrder()
    {
        var rows = new List<SourceRow>();
        foreach (var source in sources)
        {
            try
            {
                var entries = source.Sources;
                if (entries.Count == 0) entries = [new("", ProviderName(source))];
                var icon = providers.GetValueOrDefault(source.Id)?.Release.IconPng;
                foreach (var info in entries.DistinctBy(s => s.Key))
                    rows.Add(new(source.Id, info, icon));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { startupErrors[source.Id] = "The plugin could not list its sources."; }
        }
        var saved = (preferences.SourceOrder ?? []).Distinct().Index().ToDictionary(p => p.Item, p => p.Index);
        SourceRows = rows.OrderBy(row => saved.GetValueOrDefault(row.Key, int.MaxValue))
            .ThenByDescending(row => row.Info.Priority).ToArray();
        Notify(nameof(SourceRows), nameof(HasSources), nameof(SourceLimitIndex));
    }

    public void MoveSource(SourceRow row, int direction)
    {
        var order = SourceRows.ToList();
        var from = order.IndexOf(row);
        var to = from + direction;
        if (from < 0 || from == to || to < 0 || to >= order.Count) return;
        order.RemoveAt(from);
        order.Insert(to, row);
        var keys = order.Select(item => item.Key).Concat(preferences.SourceOrder ?? []).Distinct().Take(512).ToArray();
        Update(preferences with { SourceOrder = keys });
    }

    private void ClearSources()
    {
        Cancel(ref sourceRequest);
        CheckingSources = false;
        SourceButtons = [];
        SourceStatus = null;
        Notify(nameof(SourceButtons), nameof(CheckingSources), nameof(SourceStatus));
    }

    private async Task LoadSourcesAsync(GameCard card)
    {
        var game = card.Game;
        var title = game.Title;
        if (!HasSources || string.IsNullOrWhiteSpace(title) || title.Length > 160 || IsAddress(title) || title.Any(char.IsControl)) return;
        var stores = (game.Stores ?? []).Where(s => s.Identifier is { Length: > 0 and <= 128 } && s.Name.Length <= 80)
            .Select(s => new StoreIdentity(s.Name, s.Identifier!)).Distinct().Take(32).ToArray();
        var query = new GameQuery(title, card.ProviderId, card.ProviderId == null ? null : game.AppId, game.ReleaseDate?.Year, stores);
        var token = Begin(ref sourceRequest);
        CheckingSources = true;
        Notify(nameof(CheckingSources));
        var replies = await Task.WhenAll(sources.Select(source => QuerySourceAsync(source, query, token)));
        if (token.IsCancellationRequested) return;
        var matches = replies.SelectMany(reply => reply.Matches).ToDictionary(pair => pair.Key, pair => pair.Value);
        var buttons = SourceRows.Where(row => matches.ContainsKey((row.PluginId, row.Info.Key)))
            .Take(preferences.SourceLimit)
            .Select((row, rank) => new SourceButton(row, matches[(row.PluginId, row.Info.Key)], rank == 0)).ToList();
        SourceButtons = buttons;
        var errors = replies.Select(reply => reply.Error).Where(error => error != null);
        SourceStatus = string.Join(" · ", errors);
        if (SourceStatus.Length == 0) SourceStatus = SourceButtons.Count == 0 ? "No sources found." : null;
        CheckingSources = false;
        Notify(nameof(SourceButtons), nameof(CheckingSources), nameof(SourceStatus));
    }

    private async Task<(Dictionary<(string, string), SourceListing[]> Matches, string? Error)> QuerySourceAsync(
        IDownloadSource source, GameQuery query, CancellationToken token)
    {
        var name = ProviderName(source);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var request = source.Capability<IGameSourceSearch>() is { } search
                ? search.FindAsync(query, timeout.Token) : source.SearchAsync(query.Title, timeout.Token);
            var results = await request.WaitAsync(timeout.Token);
            var groups = results.GroupBy(result => result.SourceKey)
                .Select(group => (group.Key, Items: group.DistinctBy(r => (r.Target.AbsoluteUri, r.Action, r.ActionId))
                    .Select(r => SourceListing.From(r, source))
                    .OfType<SourceListing>().Take(20).ToArray()))
                .Where(group => group.Items.Length > 0);
            return (groups.ToDictionary(group => (source.Id, group.Key), group => group.Items), null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is PluginFailureException failure) return ([], $"{name} · {failure.Message}");
            return ([], ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable }
                ? $"{name} is busy. Try again shortly." : $"{name} is unavailable.");
        }
    }
}
