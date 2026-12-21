// Match a listing to the game and collect its mirrors and published checksums.
using System.Text.RegularExpressions;
using Daunloader.PluginContracts;
using HtmlAgilityPack;

namespace Daunloader.Plugins.SteamRIP;

public sealed partial class SteamRIPSource(HttpMessageHandler handler)
    : SiteSearch("org.daunloader.steamrip", new Uri("https://steamrip.com/"),
        new("", "SteamRIP"), handler), IListingImporter
{
    public SteamRIPSource() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    protected override async Task<SourceResult> SearchPageAsync(string title, Uri url, CancellationToken token)
    {
        // The public search page can be available even when the WordPress API is disabled.
        try
        {
            var search = await ListingPageAsync(url, token).ConfigureAwait(false);
            if (search == null) return BrowserListing(title, url);
            if (TryListing(title, search) is { } listing) return listing;
            var match = search.Descendants("a").Where(a => MatchesTitle(title, Text(a)))
                .Select(WebLink).FirstOrDefault(link => link is { Host: "steamrip.com" } && link != url);
            if (match != null)
            {
                url = match;
                var page = await ListingPageAsync(match, token).ConfigureAwait(false);
                if (page != null && TryListing(title, page) is { } game) return game;
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        return BrowserListing(title, url);
    }

    protected override bool MatchesTitle(string requested, string actual)
    {
        var title = TitleSuffix().Replace(actual, "");
        return string.Equals(Key(requested), Key(title), StringComparison.OrdinalIgnoreCase);
    }

    private static string Key(string name) => string.Concat(name.Where(char.IsLetterOrDigit));

    public SourceResult ReadListing(string title, string html) =>
        TryListing(title, Html(html)) ?? throw new InvalidDataException();

    private SourceResult? TryListing(string title, HtmlNode root)
    {
        var heading = root.Descendants("h1").FirstOrDefault(n => MatchesTitle(title, Text(n))) ?? root.Descendants("title").FirstOrDefault();
        var canonical = root.Descendants("link").FirstOrDefault(n => n.GetAttributeValue("rel", "") == "canonical");
        if (heading == null || !MatchesTitle(title, Text(heading)) || canonical == null ||
            WebLink(canonical) is not { Host: "steamrip.com" } page) return null;
        var body = root.Descendants().FirstOrDefault(n => n.HasClass("entry-content"))
            ?? root.Descendants("article").FirstOrDefault() ?? root;
        var result = Listing(title, page, body);
        return result.Alternatives.Count == 0 ? null : result;
    }

    protected override IEnumerable<SourceOption> Options(HtmlNode post) =>
        Hosts(post).OrderByDescending(o => IsBzzhr(o.Target));

    private static bool IsBzzhr(Uri page) => page.Host is "bzzhr.to" or "www.bzzhr.to";

    private static IEnumerable<SourceOption> Hosts(HtmlNode post)
    {
        var inDownloads = false;
        foreach (var node in post.Descendants())
        {
            if (node.Name is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            {
                var heading = Text(node);
                inDownloads = heading.Contains("download", StringComparison.OrdinalIgnoreCase) &&
                    !heading.StartsWith("How to", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (node.Name != "a" || WebLink(node) is not { } link ||
                link.Host == "steamrip.com" || link.Host.EndsWith(".steamrip.com", StringComparison.Ordinal)) continue;

            // A post can use a group of mirror buttons without a separate heading.
            var label = Text(node);
            if (!inDownloads && !label.Equals("Download Here", StringComparison.OrdinalIgnoreCase) &&
                !node.AncestorsAndSelf().Any(n => n.GetClasses().Any(c =>
                c.Contains("download", StringComparison.OrdinalIgnoreCase) || c is "button" or "wp-block-button" or "su-button"))) continue;
            var host = link.Host.StartsWith("www.", StringComparison.Ordinal) ? link.Host[4..] : link.Host;
            if (label.Length is 0 or > 45 || !host.StartsWith(label + ".", StringComparison.OrdinalIgnoreCase))
                label = link.Host;
            label = host switch
            {
                "bzzhr.to" => "BZZHR",
                "gofile.io" => "GoFile",
                "fileditch.com" => "Fileditch",
                _ => label
            };
            yield return new(label, link, SourceAction.Files);
        }
    }

    public override async Task<IReadOnlyList<SourceFile>> FilesAsync(Uri mirror, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mirror);
        if (!Safe(mirror)) throw new InvalidDataException();
        if (IsArchive(mirror)) return [new(Uri.UnescapeDataString(mirror.Segments.Last()), mirror)];
        var root = await PageAsync(mirror, cancellationToken).ConfigureAwait(false);
        var name = root.Descendants().Where(n => n.Name is "h1" or "h2" or "h3" or "strong" || n.Id == "filename")
            .Concat(root.Descendants("title")).Select(n => ArchiveName().Match(Text(n))).FirstOrDefault(m => m.Success)?.Value;
        var visible = root.Descendants().Where(n => n.NodeType == HtmlNodeType.Text && n.ParentNode?.Name is not ("script" or "style"));
        var hash = Checksum().Match(string.Join(" ", visible.Select(Text)));
        if (string.IsNullOrEmpty(name) || IsBzzhr(mirror) && !hash.Success) throw new InvalidDataException();
        return [new(name, mirror, Sha256: hash.Success ? hash.Groups[1].Value.ToUpperInvariant() : null)];
    }

    public override async Task<Uri> ResolveAsync(Uri page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!Safe(page)) throw new InvalidDataException();
        if (IsArchive(page)) return page;
        if (IsBzzhr(page))
        {
            PluginFailureException? failure = null;
            try
            {
                // Public BZZHR pages resolve through the same button flow as other hosts.
                var publicRoot = await PageAsync(page, cancellationToken).ConfigureAwait(false);
                return await DownloadLinkAsync(page, publicRoot, cancellationToken).ConfigureAwait(false);
            }
            catch (PluginFailureException ex) when (ex.Reason is PluginFailure.NoFile or PluginFailure.NeedsBrowser)
            {
                failure = ex;
            }
            const string action = """
                (() => {
                  const a = document.querySelector('a[hx-get][class*="download"]');
                  if (!a) return '';
                  return fetch(a.getAttribute('hx-get'), { headers: { 'HX-Request': 'true' } })
                    .then(r => r.headers.get('hx-redirect') || r.headers.get('location') || '');
                })()
                """;
            var solved = await SolveAsync(page, action, cancellationToken).ConfigureAwait(false);
            if (solved is { Solved: true, Data: { Length: > 0 } data } &&
                Uri.TryCreate(data.Trim(), UriKind.Absolute, out var direct) && Safe(direct)) return direct;
            if (failure != null) throw failure;
            throw new PluginFailureException(PluginFailure.NoFile);
        }
        var root = await PageAsync(page, cancellationToken).ConfigureAwait(false);
        return await DownloadLinkAsync(page, root, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsArchive(Uri page) => !IsBzzhr(page) && ArchiveName().IsMatch(page.Segments.Last());

    [GeneratedRegex(@"\s+(?:free download|download free|\|\s*steamrip).*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TitleSuffix();
    [GeneratedRegex(@"^[^\\/<>:\r\n]{1,155}\.(?:rar|zip|7z)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveName();
    [GeneratedRegex(@"SHA-?256\s*:\s*([0-9a-f]{64})(?![0-9a-f])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Checksum();
}
