// Shared listing search and browser handoff for plugins that read posts from a site.
using System.Net;
using System.Text;
using System.Text.Json;
using Daunloader.PluginContracts;
using Daunloader.Plugins.SiteVerification;
using HtmlAgilityPack;

namespace Daunloader.Plugins;

public abstract class SiteSearch(string id, Uri site, SourceInfo source, HttpMessageHandler handler) : IPackageSource, IServiceConsumer, IDisposable
{
    private IPluginServices? services;
    private readonly IServiceConsumer? requestHandler = handler as IServiceConsumer;

    public void Connect(IPluginServices services)
    {
        this.services = services;
        requestHandler?.Connect(services);
    }

    protected HttpClient Client { get; } = new(handler)
    {
        BaseAddress = site,
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1 << 20
    };

    public string Id => id;
    public IReadOnlyList<SourceInfo> Sources { get; } = [source];
    public IReadOnlyList<PluginSetting> Settings => [];
    public string? Validate(IReadOnlyDictionary<string, string> values) => null;
    public void Configure(IReadOnlyDictionary<string, string> values) { }
    public Task TestAsync(CancellationToken cancellationToken) => SearchAsync("DaunloaderConnectionTest", cancellationToken);

    public async Task<IReadOnlyList<SourceResult>> SearchAsync(string title, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString(title);
        // One title search returns the listing bodies. Never follow links while discovering options.
        var endpoint = new Uri(site, $"wp-json/wp/v2/posts?search={query}&search_columns%5B%5D=post_title&_fields=link,title,content&per_page=8");
        var search = new Uri(site, $"?s={query}");
        using var reply = await GetWithSolverAsync(endpoint, endpoint, true, cancellationToken).ConfigureAwait(false);
        if (reply == null) return [BrowserListing(title, search)];
        if (reply.StatusCode == HttpStatusCode.NotFound || (int)reply.StatusCode is >= 300 and < 400)
            return [await SearchPageAsync(title, search, cancellationToken).ConfigureAwait(false)];

        reply.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        var results = new List<SourceResult>();
        var count = 0;
        foreach (var row in json.RootElement.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("link", out var url) || url.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var page) ||
                page.Scheme != site.Scheme || page.Host != site.Host || !page.IsDefaultPort || page.UserInfo.Length != 0) continue;
            var cleaned = ListingTitles.Clean(Rendered(row, "title"));
            if (cleaned.Length > 0 && MatchesTitle(title, cleaned))
                results.Add(Listing(cleaned, page, Html(Rendered(row, "content"))));
            if (++count == 8) break;
        }
        return results;
    }

    private static string Rendered(JsonElement row, string field) =>
        row.TryGetProperty(field, out var data) && data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty("rendered", out var html) && html.ValueKind == JsonValueKind.String ? html.GetString()! : "";

    protected abstract IEnumerable<SourceOption> Options(HtmlNode post);
    public abstract Task<IReadOnlyList<SourceFile>> FilesAsync(Uri mirror, CancellationToken cancellationToken);
    public abstract Task<Uri> ResolveAsync(Uri page, CancellationToken cancellationToken);

    protected virtual bool MatchesTitle(string requested, string actual) => true;
    protected virtual Task<SourceResult> SearchPageAsync(string title, Uri url, CancellationToken token) =>
        Task.FromResult(BrowserListing(title, url));

    protected async Task<bool> NeedsBrowserAsync(HttpResponseMessage response, bool expectsJson, CancellationToken token)
    {
        if (services == null)
            return response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized ||
                expectsJson && response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html";
        if (response.RequestMessage?.Options.TryGetValue(SiteVerificationClient.Assessed, out var assessed) == true && assessed)
            return response.RequestMessage.Options.TryGetValue(SiteVerificationClient.NeedsBrowser, out var needsBrowser) && needsBrowser;
        var decision = await SiteVerificationClient.AssessListingAsync(services, response, expectsJson, token).ConfigureAwait(false);
        if (decision == SiteAction.Retry)
            throw new HttpRequestException("Try again later.", null, response.StatusCode);
        return decision == SiteAction.Verify;
    }

    protected SourceResult BrowserListing(string title, Uri url) => this is IListingImporter
        ? new(title, url, SourceAction.Page, $"Open {site.Host} in your browser. Save the game page as HTML, then load it here.")
        {
            Alternatives = [new("Load saved listing…", site, SourceAction.ImportListing)]
        }
        : new(title, url, SourceAction.Page, site.Host);

    protected SourceResult Listing(string title, Uri url, HtmlNode post) => new(title, url, SourceAction.Page, site.Host)
    {
        Alternatives = Options(post).DistinctBy(o => (o.Target.AbsoluteUri, o.FileHost)).ToArray()
    };

    protected static HtmlNode Html(string content)
    {
        var doc = new HtmlDocument { OptionMaxNestedChildNodes = 96 };
        doc.LoadHtml(content);
        return doc.DocumentNode;
    }

    protected async Task<HtmlNode> PageAsync(Uri url, CancellationToken token) =>
        await ListingPageAsync(url, token).ConfigureAwait(false) ?? throw new PluginFailureException(PluginFailure.NeedsBrowser);

    protected virtual Uri? SolverReferer => site;

    protected Task<SiteSolveResponse?> SolveAsync(Uri page, string? script, CancellationToken token, int timeoutSeconds = 15) =>
        SiteVerificationClient.SolveAsync(services, page, script, token, SolverReferer, timeoutSeconds);

    /// <summary>Raw page request without asking Site Verification first. Returns null for refusals or challenges.</summary>
    protected async Task<HtmlNode?> TryRawPageAsync(Uri url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Headers.TryGetValues("cf-mitigated", out var values) &&
            values.Contains("challenge", StringComparer.OrdinalIgnoreCase)) return null;
        await response.Content.LoadIntoBufferAsync(2 << 20, token).ConfigureAwait(false);
        return Html(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
    }

    protected async Task<HttpResponseMessage?> GetWithSolverAsync(Func<HttpRequestMessage> create, Uri page, bool expectsJson,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(create);
        var response = await Client.SendAsync(create(), HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        try
        {
            if (!await NeedsBrowserAsync(response, expectsJson, token).ConfigureAwait(false)) return response;
        }
        catch { response.Dispose(); throw; }
        response.Dispose();
        var script = expectsJson ? "fetch(location.href,{headers:{Accept:'application/json'}}).then(r=>r.text())" : null;
        var solved = await SolveAsync(page, script, token).ConfigureAwait(false);
        if (solved is not { Solved: true }) return null;
        var body = expectsJson ? solved.Data : solved.Html;
        if (!string.IsNullOrEmpty(body))
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, expectsJson ? "application/json" : "text/html")
            };
        }
        response = await Client.SendAsync(create(), HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        try
        {
            if (!await NeedsBrowserAsync(response, expectsJson, token).ConfigureAwait(false)) return response;
        }
        catch { response.Dispose(); throw; }
        response.Dispose();
        return null;
    }

    protected Task<HttpResponseMessage?> GetWithSolverAsync(Uri url, Uri page, bool expectsJson, CancellationToken token) =>
        GetWithSolverAsync(() => new HttpRequestMessage(HttpMethod.Get, url), page, expectsJson, token);

    protected async Task<HtmlNode?> ListingPageAsync(Uri url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        token = timeout.Token;
        var current = url;
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            using var response = await GetWithSolverAsync(current, current, false, token).ConfigureAwait(false);
            if (response == null) return null;
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                response.Headers.Location is { } location && Uri.TryCreate(current, location, out var next) &&
                next != current && Safe(next) && SameSite(current, next))
            {
                current = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(2 << 20, token).ConfigureAwait(false);
            return Html(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        }
        throw new PluginFailureException(PluginFailure.InvalidResponse);
    }

    protected async Task<Uri> DownloadLinkAsync(Uri page, HtmlNode root, CancellationToken token)
    {
        foreach (var button in root.Descendants().Where(IsDownloadButton))
        {
            var target = button.GetAttributeValue("hx-get", "");
            if (target.Length > 0 && Uri.TryCreate(page, WebUtility.HtmlDecode(target), out var endpoint) &&
                Safe(endpoint) && endpoint.Host == page.Host && endpoint.AbsolutePath.EndsWith("/download", StringComparison.Ordinal))
            {
                var fallback = false;
                using (var request = new HttpRequestMessage(HttpMethod.Get, endpoint))
                {
                    request.Headers.Add("HX-Request", "true");
                    request.Headers.Referrer = page;
                    using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode && response.Headers.TryGetValues("HX-Redirect", out var values) &&
                        Uri.TryCreate(page, values.FirstOrDefault(), out var redirect) && Safe(redirect)) return redirect;
                    if ((int)response.StatusCode is 302 or 303 or 307 or 308 && response.Headers.Location is { } location &&
                        Uri.TryCreate(page, location, out var file) && Safe(file)) return file;
                    fallback = (int)response.StatusCode is 401 or 403 or 429 or 503;
                }
                if (fallback)
                {
                    var literal = JsonSerializer.Serialize(endpoint.AbsoluteUri);
                    var script = $"fetch({literal},{{headers:{{'HX-Request':'true'}}}}).then(r=>r.headers.get('hx-redirect')||r.headers.get('location')||'')";
                    var solved = await SolveAsync(page, script, token).ConfigureAwait(false);
                    if (solved is { Solved: true, Data: { Length: > 0 } data } &&
                        Uri.TryCreate(data.Trim(), UriKind.Absolute, out var resolved) && Safe(resolved)) return resolved;
                }
            }
            var targetUrl = WebUtility.HtmlDecode(DownloadTarget(button)).Trim();
            if (targetUrl.Length > 0 && Uri.TryCreate(page, targetUrl, out var direct) && direct != page &&
                SameSite(page, direct)) return direct;
        }
        throw new PluginFailureException(PluginFailure.NoFile);
    }

    private static bool IsDownloadButton(HtmlNode node)
    {
        if (node.Name is not ("a" or "button" or "input") || node.Attributes.Contains("disabled") || node.HasClass("disabled") ||
            node.GetAttributeValue("aria-disabled", "").Equals("true", StringComparison.OrdinalIgnoreCase)) return false;
        if (node.Name == "input" && !node.GetAttributeValue("type", "").Equals("submit", StringComparison.OrdinalIgnoreCase))
            return false;

        return node.Attributes.Contains("download") || node.Attributes.Contains("data-download-url") ||
            string.Equals(node.Id, "download", StringComparison.OrdinalIgnoreCase) ||
            Label(Text(node)) || Label(node.GetAttributeValue("aria-label", "")) || Label(node.GetAttributeValue("title", "")) ||
            node.Name == "input" && Label(node.GetAttributeValue("value", ""));

        static bool Label(string value) => value.TrimStart().StartsWith("Download", StringComparison.OrdinalIgnoreCase);
    }

    private static string DownloadTarget(HtmlNode button)
    {
        // A plain GET button can be a link in form markup. Never submit fields or run page code here.
        if (button.Name == "a" || button.Ancestors("form").FirstOrDefault() is not { } form)
            return button.GetAttributeValue("data-download-url", button.GetAttributeValue("href", ""));
        if (!button.GetAttributeValue("type", "submit").Equals("submit", StringComparison.OrdinalIgnoreCase) ||
            !button.GetAttributeValue("formmethod", form.GetAttributeValue("method", "get")).Equals("get", StringComparison.OrdinalIgnoreCase) ||
            button.Attributes.Contains("name") || form.Descendants().Any(n => n != button &&
                n.Name is "input" or "textarea" or "select" or "button" or "iframe" or "script") ||
            form.OuterHtml.Contains("captcha", StringComparison.OrdinalIgnoreCase) ||
            form.OuterHtml.Contains("turnstile", StringComparison.OrdinalIgnoreCase)) return "";
        return button.GetAttributeValue("formaction", form.GetAttributeValue("action", ""));
    }

    protected static bool SameSite(Uri page, Uri target) => Safe(target) &&
        (target.IdnHost == page.IdnHost || target.IdnHost.EndsWith("." + page.IdnHost, StringComparison.Ordinal));

    protected static bool Safe(Uri url) => WebUrl.IsPublicHttps(url);

    protected static string Text(HtmlNode node) => WebUtility.HtmlDecode(node.InnerText).Trim();
    protected static string Href(HtmlNode node) => WebUtility.HtmlDecode(node.GetAttributeValue("href", "")).Trim();

    protected static Uri? WebLink(HtmlNode node)
    {
        var value = Href(node);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || !Safe(url) || value.Any(char.IsControl)) return null;
        return url;
    }

    public void Dispose()
    {
        Client.Dispose();
        GC.SuppressFinalize(this);
    }
}
