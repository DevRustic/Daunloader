// Collect the selected mirror’s parts and resolve one public file page when its queue slot opens.
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Daunloader.Core;
using Daunloader.PluginContracts;
using HtmlAgilityPack;

namespace Daunloader.Plugins.FitGirl;

public sealed partial class FitGirlSource(HttpMessageHandler handler)
    : SiteSearch("org.daunloader.fitgirl", new Uri("https://fitgirl-repacks.site/"),
        new("", "FitGirl Repacks"), new MirrorRequests(handler)), IListingImporter, IFileListReader
{
    private const string PasteHost = "paste.fitgirl-repacks.site";
    private const string FastHost = "fuckingfast.co";
    private const string DataHost = "datanodes.to";
    private const string DataNodesScript = """
        (() => {
          const free = document.querySelector('[data-dl-free]');
          if (free) {
            if (free.disabled) return '__wait__';
            const label = free.innerText || '';
            if (free.getAttribute('aria-disabled') === 'true' ||
                /Ready in|Starting in|Starting download|Download started/i.test(label)) return '__wait__';
            free.click();
            return '__wait__';
          }
          const button = document.getElementById('method_free');
          if (!button || button.disabled) return '__wait__';
          button.click();
          return '__next__';
        })()
        """;
    protected override Uri? SolverReferer => null;
    internal static bool IsMirror(string host) => host is FastHost or DataHost;

    public FitGirlSource() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    public SourceResult ReadListing(string title, string html)
    {
        var root = Html(html);
        var canonical = root.Descendants("link").FirstOrDefault(n => n.GetAttributeValue("rel", "") == "canonical");
        var article = root.Descendants("article").FirstOrDefault();
        var heading = article?.Descendants("h1").FirstOrDefault();
        if (canonical == null || WebLink(canonical) is not { Host: "fitgirl-repacks.site" } url ||
            article == null || heading == null || !ListingTitleMatches(title, Text(heading)))
            throw new InvalidDataException();
        var result = Listing(title, url, article);
        return result.Alternatives.Count == 0 ? throw new InvalidDataException() : result;
    }

    private static bool ListingTitleMatches(string title, string heading)
    {
        if (!heading.StartsWith(title, StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = heading.AsSpan(title.Length);
        return suffix.IsEmpty || suffix is [' ', '–' or '-' or '—', ' ', 'v' or 'V', >= '0' and <= '9', ..];
    }

    protected override IEnumerable<SourceOption> Options(HtmlNode post)
    {
        Uri? fast = null, data = null;
        var torrentRows = new Dictionary<HtmlNode, bool>();
        Uri? magnet = null, alternate = null;
        foreach (var anchor in post.Descendants("a"))
        {
            // Multiple index links can precede a magnet. Keep each torrent in its own row.
            var row = anchor.Ancestors().FirstOrDefault(n => n.Name is "li" or "tr" or "p");
            if (row != null && torrentRows.TryGetValue(row, out var preferred) && Magnet(anchor) is { } target)
            {
                if (preferred) magnet ??= target;
                else alternate ??= target;
                continue;
            }
            if (WebLink(anchor) is not { } link) continue;
            var label = Text(anchor);
            if (link.Host is PasteHost or FastHost &&
                label.Equals("Filehoster: FuckingFast", StringComparison.OrdinalIgnoreCase))
                fast ??= link;
            if (link.Host is PasteHost or DataHost &&
                label.Equals("Filehoster: DataNodes", StringComparison.OrdinalIgnoreCase))
                data ??= link;

            if (row == null) continue;
            if (link.Host is "1337x.to" or "www.1337x.to") torrentRows[row] = true;
            if (link.Host is "rutor.info" or "rutor.org" or "rutor.is") torrentRows.TryAdd(row, false);
        }
        magnet ??= alternate;
        if (fast != null) yield return Mirror("FuckingFast", fast, FastHost);
        if (magnet != null) yield return new("Magnet", magnet, SourceAction.Magnet);
        if (data != null) yield return Mirror("DataNodes", data, DataHost);
    }

    private static SourceOption Mirror(string label, Uri url, string host) =>
        new(label, url, SourceAction.Files) { FileHost = url.Host == PasteHost ? host : null };

    public override Task<IReadOnlyList<SourceFile>> FilesAsync(Uri mirror, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mirror);
        if (!Safe(mirror) || !IsMirror(mirror.Host))
            throw new InvalidDataException();
        return FilesFromPagesAsync([mirror], false, cancellationToken);
    }

    public async Task<IReadOnlyList<SourceFile>> ReadFileListAsync(FileListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var page = request.Page;
        if (!Safe(page) || page.Host != PasteHost || !IsMirror(request.Host))
            throw new InvalidDataException();
        var pages = new List<Uri>();
        if (request.Links != null)
        {
            CollectText(request.Links);
        }
        else if (page.Fragment.Length > 0)
        {
            // Confirmation links can be single-use. Leave those to the user's browser.
            if (page.Fragment.StartsWith("#-", StringComparison.Ordinal) || page.Fragment.StartsWith("#%2D", StringComparison.OrdinalIgnoreCase)) throw new FileListException(FileListIssue.NeedsBrowser);
            var url = new Uri(page.GetLeftPart(UriPartial.Query));
            using var response = await GetWithSolverAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.ParseAdd("application/json");
                return request;
            }, url, true, cancellationToken).ConfigureAwait(false) ?? throw new FileListException(FileListIssue.NeedsBrowser);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(2 << 20, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            CollectText(PrivateBin.Read(body, page.Fragment));
        }
        else
        {
            var root = await ListingPageAsync(page, cancellationToken).ConfigureAwait(false)
                ?? throw new FileListException(FileListIssue.NeedsBrowser);
            foreach (var node in root.Descendants())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node.Name == "a" && WebLink(node) is { } href && href.Host == request.Host) pages.Add(href);
                if (node.NodeType == HtmlNodeType.Text && node.ParentNode?.Name is not ("script" or "style"))
                    CollectText(WebUtility.HtmlDecode(node.InnerText));
            }
        }
        return await FilesFromPagesAsync(pages, true, cancellationToken).ConfigureAwait(false);

        void CollectText(string text)
        {
            if (text.Length > 2 << 20) throw new FileListException(FileListIssue.TooLarge);
            foreach (Match match in LinkPattern().Matches(text))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var link = match.Value.TrimEnd(')', ']', '>', ',', ';');
                if (Uri.TryCreate(link, UriKind.Absolute, out var url) && Safe(url) && url.Host == request.Host)
                    pages.Add(url);
            }
        }
    }

    private async Task<IReadOnlyList<SourceFile>> FilesFromPagesAsync(List<Uri> pages, bool paste, CancellationToken cancellationToken)
    {
        var files = new List<SourceFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in pages.DistinctBy(p => p.AbsoluteUri))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = page.Host == FastHost ? page.Fragment.TrimStart('#') : page.Segments.Last();
            var name = Uri.UnescapeDataString(path);
            if (name.Length == 0 && !paste)
            {
                var root = await PageAsync(page, cancellationToken).ConfigureAwait(false);
                name = root.Descendants("h1").Select(Text).FirstOrDefault() ?? "";
            }
            if (!FilePattern().IsMatch(name) || !names.Add(name)) continue;
            string? group = null;
            if (ComponentMarker().IsMatch(name))
            {
                // Keep the first spelling for every part, even if the host varies the casing.
                var stem = PartPattern().Replace(name, "");
                if (groups.Add(stem)) group = stem;
                else groups.TryGetValue(stem, out group);
            }
            files.Add(new(name, new Uri(page.GetLeftPart(UriPartial.Query)), group));
        }
        if (files.Count == 0) throw new FileListException(FileListIssue.NoMatchingLinks);
        if (files.Count > 1000) throw new FileListException(FileListIssue.TooLarge);
        foreach (var group in files.Select(f => SplitPattern().Match(f.Name)).Where(m => m.Success)
            .GroupBy(m => m.Groups[1].Value, StringComparer.OrdinalIgnoreCase))
        {
            var numbers = group.Select(m => int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)).Order();
            if (!numbers.SequenceEqual(Enumerable.Range(1, group.Count()))) throw new FileListException(FileListIssue.MissingPart);
        }
        return files.OrderBy(f => f.OptionalGroup != null).ToArray();
    }

    public override async Task<Uri> ResolveAsync(Uri page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!Safe(page) || !IsMirror(page.Host)) throw new InvalidDataException();
        HtmlNode? root = null;
        if (page.Host == FastHost)
        {
            // Try a direct page request first so public pages and offline fixtures avoid the browser.
            root = await TryRawPageAsync(page, cancellationToken).ConfigureAwait(false);
            if (root != null)
            {
                foreach (var script in root.Descendants("script"))
                    if (FastDownload().Match(script.InnerText) is { Success: true } match &&
                        Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var direct) && SameSite(page, direct)) return direct;
                try { return await DownloadLinkAsync(page, root, cancellationToken).ConfigureAwait(false); }
                catch (PluginFailureException ex) when (ex.Reason == PluginFailure.NoFile) { }
            }
            // Run the page's own download action in the cleared browser session.
            var endpoint = JsonSerializer.Serialize("/f" + page.AbsolutePath.TrimEnd('/') + "/go");
            var action = $"fetch({endpoint}, {{ method: 'POST', headers: {{ 'HX-Request': 'true' }} }}).then(r => r.headers.get('hx-redirect') || '')";
            var solved = await SolveAsync(page, action, cancellationToken).ConfigureAwait(false);
            if (solved is { Solved: true, Data: { Length: > 0 } data } &&
                Uri.TryCreate(data.Trim(), UriKind.Absolute, out var target) && SameSite(page, target)) return target;
            if (solved is { Solved: true, Html.Length: > 0 })
            {
                var solvedRoot = Html(solved.Html);
                foreach (var script in solvedRoot.Descendants("script"))
                    if (FastDownload().Match(script.InnerText) is { Success: true } match &&
                        Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var direct) && SameSite(page, direct)) return direct;
            }
            if (root != null) throw new PluginFailureException(PluginFailure.NoFile);
            throw new PluginFailureException(PluginFailure.NeedsBrowser);
        }
        if (page.Host == DataHost)
        {
            try { root = await PageAsync(page, cancellationToken).ConfigureAwait(false); }
            catch (HttpRequestException ex) when (ex.StatusCode != HttpStatusCode.TooManyRequests) { }
            if (root != null)
            {
                var form = DownloadForm(root);
                if (form == null)
                {
                    try { return await DownloadLinkAsync(page, root, cancellationToken).ConfigureAwait(false); }
                    catch (PluginFailureException ex) when (ex.Reason == PluginFailure.NoFile) { }
                }
                else if (!InteractiveForm(root, form))
                {
                    try { return await SubmitDownloadAsync(page, form, cancellationToken).ConfigureAwait(false); }
                    catch (PluginFailureException ex) when (ex.Reason == PluginFailure.NoFile) { }
                    catch (HttpRequestException ex) when (ex.StatusCode != HttpStatusCode.TooManyRequests) { }
                }
            }
            // The public flow is a two-step page and only starts the transfer from its own script.
            var solved = await SolveAsync(page, DataNodesScript, cancellationToken, 30).ConfigureAwait(false);
            if (solved is { Solved: true, Data: { Length: > 0 } data } &&
                Uri.TryCreate(data.Trim(), UriKind.Absolute, out var direct) && Safe(direct)) return direct;
            if (root != null) throw new PluginFailureException(PluginFailure.NoFile);
            throw new PluginFailureException(PluginFailure.NeedsBrowser);
        }
        return await DownloadLinkAsync(page, root!, cancellationToken).ConfigureAwait(false);

        static HtmlNode? DownloadForm(HtmlNode root) =>
            root.Descendants("form").FirstOrDefault(f => f.Descendants("input").Any(n =>
                n.GetAttributeValue("name", "") == "op" && n.GetAttributeValue("value", "") is "download1" or "download2"));

        static bool InteractiveForm(HtmlNode root, HtmlNode form) =>
            form.Descendants().Any(n => n.Name is "button" or "input" &&
                (n.Attributes.Contains("disabled") ||
                 n.GetAttributeValue("aria-disabled", "").Equals("true", StringComparison.OrdinalIgnoreCase))) ||
            root.OuterHtml.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"https://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();
    [GeneratedRegex(@"\.(?:rar|zip|7z|bin|7z\.\d{3}|zip\.\d{3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilePattern();
    // Match publisher tags as words, wherever the installer or release prefix puts them.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:fg|fit[\s._-]*girl)[\s._-]+(?:optional|selective)[\s._-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComponentMarker();
    [GeneratedRegex(@"^(.+?)(?:\.part|(?<=\.zip|\.7z)\.)([0-9]{1,5})(?:\.rar)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitPattern();
    [GeneratedRegex(@"(?:\.part\d+)?\.(?:rar|zip|7z|bin)(?:\.\d{3})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartPattern();
    [GeneratedRegex(@"window\.open\(\s*[""'](https://[a-zA-Z0-9.-]+/dl/[^""'\s]+)[""']")]
    private static partial Regex FastDownload();

    private async Task<Uri> SubmitDownloadAsync(Uri page, HtmlNode form, CancellationToken token)
    {
        var action = WebUtility.HtmlDecode(form.GetAttributeValue("action", ""));
        if (!form.GetAttributeValue("method", "").Equals("post", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(page, action, out var endpoint) || !Safe(endpoint) || endpoint.Host != page.Host ||
            form.OuterHtml.Contains("captcha", StringComparison.OrdinalIgnoreCase) ||
            form.OuterHtml.Contains("turnstile", StringComparison.OrdinalIgnoreCase))
            throw new PluginFailureException(PluginFailure.NoFile);

        var submit = form.Descendants().FirstOrDefault(n => (n.Name is "button" or "input") &&
            n.GetAttributeValue("type", n.Name == "button" ? "submit" : "") == "submit" &&
            (Text(n) + n.GetAttributeValue("value", "")).Contains("download", StringComparison.OrdinalIgnoreCase));
        if (submit == null) throw new PluginFailureException(PluginFailure.NoFile);
        var fields = form.Descendants("input").Where(n => n.GetAttributeValue("type", "") == "hidden")
            .Append(submit).Where(n => n.Attributes.Contains("name") && !n.Attributes.Contains("disabled"))
            .Select(n => KeyValuePair.Create(n.GetAttributeValue("name", ""), WebUtility.HtmlDecode(n.GetAttributeValue("value", ""))));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = page;
        using var reply = await Client.SendAsync(request, token).ConfigureAwait(false);
        if (reply.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther && reply.Headers.Location is { } location &&
            Uri.TryCreate(page, location, out var redirect) && SameSite(page, redirect)) return redirect;
        reply.EnsureSuccessStatusCode();
        var body = await reply.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (reply.Content.Headers.ContentType?.MediaType == "application/json")
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("url", out var url) &&
                Uri.TryCreate(url.GetString(), UriKind.Absolute, out var file) && SameSite(page, file)) return file;
            throw new PluginFailureException(PluginFailure.NoFile);
        }
        return await DownloadLinkAsync(page, Html(body), token).ConfigureAwait(false);
    }

    private static Uri? Magnet(HtmlNode anchor)
    {
        var value = Href(anchor);
        return value.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) &&
            TorrentTarget.Parse(value) is { IsMagnet: true } && Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;
    }
}
