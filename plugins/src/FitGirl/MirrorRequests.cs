// Pace file lookups independently for each mirror. Listing and paste requests pass through.
using System.Net;
using System.Net.Http.Headers;
using Daunloader.PluginContracts;
using Daunloader.Plugins.SiteVerification;

namespace Daunloader.Plugins.FitGirl;

internal sealed class MirrorRequests(HttpMessageHandler inner) : DelegatingHandler(inner), IServiceConsumer
{
    private const int MaxWaitMilliseconds = 5000;
    private static readonly ProductInfoHeaderValue Agent = new("Daunloader-FitGirl",
        typeof(FitGirlSource).Assembly.GetName().Version!.ToString(3));
    private readonly Dictionary<string, long> nextRequest = new(StringComparer.Ordinal);
    private IPluginServices? services;

    public void Connect(IPluginServices services) => this.services = services;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri!.IdnHost;
        if (!FitGirlSource.IsMirror(host))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        request.Headers.UserAgent.Add(Agent);
        request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml, application/json");
        var pageLookup = request.Method == HttpMethod.Get && services != null;
        for (var attempt = 0; ; attempt++)
        {
            await PaceAsync(host, cancellationToken).ConfigureAwait(false);
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            try
            {
                // GET requests read a page for SiteSearch, so classify them once with its listing rules.
                SiteAssessment result;
                if (pageLookup)
                {
                    var action = await SiteVerificationClient.AssessListingAsync(services!, response, false, cancellationToken).ConfigureAwait(false);
                    result = new(action, action == SiteAction.Retry ? SiteVerificationClient.RetryAfterSeconds(response) : null);
                }
                else
                {
                    result = await SiteVerificationClient.AssessFileAsync(services, response, cancellationToken).ConfigureAwait(false);
                }
                if (result.Action == SiteAction.Continue)
                {
                    Mark(response, false);
                    return response;
                }
                // Page lookups let the shared source helper solve challenges with the page HTML.
                if (request.Method == HttpMethod.Get && result.Action != SiteAction.Retry)
                {
                    Mark(response, result.Action == SiteAction.Verify);
                    return response;
                }
                if (result.Action == SiteAction.Verify) throw new PluginFailureException(PluginFailure.NeedsBrowser);
                if (result.Action != SiteAction.Retry || !ShouldRetry(request, result.RetryAfterSeconds, attempt))
                    throw new HttpRequestException("File request failed.", null, response.StatusCode);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();
        }

        void Mark(HttpResponseMessage response, bool needsBrowser)
        {
            if (!pageLookup) return;
            response.RequestMessage = request;
            request.Options.Set(SiteVerificationClient.Assessed, true);
            request.Options.Set(SiteVerificationClient.NeedsBrowser, needsBrowser);
        }
    }

    private bool ShouldRetry(HttpRequestMessage request, int? retryAfterSeconds, int attempt)
    {
        if (retryAfterSeconds is not > 0) return false;
        var delay = retryAfterSeconds.Value * 1000L;

        // The wait applies to the remaining parts too. Never resubmit a form.
        var host = request.RequestUri!.IdnHost;
        lock (nextRequest)
        {
            var until = Environment.TickCount64 + delay;
            nextRequest[host] = Math.Max(nextRequest[host], until);
        }
        return request.Method == HttpMethod.Get && attempt == 0 && delay <= MaxWaitMilliseconds;
    }

    private async Task PaceAsync(string host, CancellationToken token)
    {
        long wait;
        lock (nextRequest)
        {
            var now = Environment.TickCount64;
            var start = Math.Max(now, nextRequest.GetValueOrDefault(host));
            wait = start - now;
            if (wait > MaxWaitMilliseconds) throw new PluginFailureException(PluginFailure.RateLimited);
            nextRequest[host] = start + 300;
        }
        if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), token).ConfigureAwait(false);
    }
}
