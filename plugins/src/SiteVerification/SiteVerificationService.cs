// Classify file responses without contacting the site or opening a browser.
using System.Text.Json;
using Daunloader.PluginContracts;

namespace Daunloader.Plugins.SiteVerification;

public sealed class SiteVerificationService : PluginService, IServiceConsumer
{
    private const string PageReadyScript = """
        (() => {
          const title = (document.title || '').toLowerCase();
          const text = document.body ? (document.body.innerText || '').slice(0, 4000).toLowerCase() : '';
          const html = document.documentElement ? document.documentElement.outerHTML.slice(0, 24000).toLowerCase() : '';
          if (title.includes('just a moment') || title.includes('attention required') ||
              title.includes('checking your browser') || title.includes('ddos-guard') ||
              title.includes('verify you are human') || title.includes('access denied')) return false;
          if (text.includes('verifying you are human') || text.includes('checking your browser') ||
              text.includes('enable javascript and cookies to continue') || text.includes('ddos-guard') ||
              text.includes('verify you are human') || text.includes('please stand by, while we are checking your browser')) return false;
          return !(html.includes('__cf_chl_opt') || html.includes('cf-chl-') || html.includes('challenge-error-text') ||
            html.includes('id="challenge-form"') || html.includes('ddos-guard'));
        })()
        """;

    private IPluginServices? services;

    public SiteVerificationService() : base(SiteVerificationClient.Id)
    {
        Register(SiteVerificationClient.ClassifyFile, (response, _) => Task.FromResult(AssessFile(response)));
        Register(SiteVerificationClient.Solve, SolveAsync);
        RegisterText("assess", (text, _) => Task.FromResult(AssessText(text, listing: true)));
        RegisterText("assess-file", (text, _) => Task.FromResult(AssessText(text, listing: false)));
    }

    public void Connect(IPluginServices services) => this.services = services;

    private async Task<SiteSolveResponse> SolveAsync(SiteSolveRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var url) || !WebUrl.IsBrowserAddress(url) ||
            request.Url.Length > 2048 || request.TimeoutSeconds is < 1 or > 30 ||
            request.Script is { Length: > 4096 } ||
            request.Referer is { Length: > 2048 } || request.Referer is { } refererText &&
            (!Uri.TryCreate(refererText, UriKind.Absolute, out var referer) || !WebUrl.IsBrowserAddress(referer)))
            throw new PluginFailureException(PluginFailure.InvalidResponse);
        if (services is not IBrowserAccess browser) throw new PluginFailureException(PluginFailure.NeedsBrowser);
        BrowserReply reply;
        try
        {
            reply = await browser.BrowseAsync(new BrowserRequest(url.AbsoluteUri, request.TimeoutSeconds)
            {
                Script = request.Script,
                WaitFor = PageReadyScript,
                Referer = request.Referer
            }, token).ConfigureAwait(false);
        }
        catch (PluginFailureException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new PluginFailureException(PluginFailure.NeedsBrowser);
        }
        if (reply is null || reply.Status is < 0 or > 599) throw new PluginFailureException(PluginFailure.InvalidResponse);
        var final = Uri.TryCreate(reply.Url, UriKind.Absolute, out var address) && WebUrl.IsBrowserAddress(address)
            ? address.AbsoluteUri : url.AbsoluteUri;
        return new(reply.Solved, reply.Status, final, reply.Html, reply.Data);
    }

    private static SiteAssessment AssessFile(FileResponse response) => response switch
    {
        { Status: < 100 or > 599 } or { RetryAfterSeconds: <= 0 } => throw new PluginFailureException(PluginFailure.InvalidResponse),
        { Challenge: true } => new(SiteAction.Verify),
        { Status: 429 or 503 } => new(SiteAction.Retry, response.RetryAfterSeconds),
        { Status: >= 400 } => new(SiteAction.Blocked),
        _ => new(SiteAction.Continue)
    };

    // Older consumers use text decisions and may offer a saved listing on a plain refusal.
    private static string AssessText(string text, bool listing)
    {
        if (text is not { Length: > 0 and <= 256 }) throw new InvalidDataException();
        return JsonSerializer.Deserialize<ListingResponse>(text) switch
        {
            { Status: < 100 or > 599 } => throw new InvalidDataException(),
            { Challenge: true } when !listing => "Browser",
            { Status: 429 } or { Status: >= 300, RetryAfter: true } => "Wait",
            { Challenge: true } => "Browser",
            { Status: 401 or 403 } or { Status: >= 200 and < 300, UnexpectedHtml: true } when listing => "Browser",
            { Status: 503 } => "Wait",
            _ => "Continue"
        };
    }
}
