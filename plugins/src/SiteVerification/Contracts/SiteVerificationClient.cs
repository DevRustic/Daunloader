// Send only response metadata to Site Verification. The provider keeps the page and its contents.
using System.Text.Json;
using System.Text.Json.Serialization;
using Daunloader.PluginContracts;

namespace Daunloader.Plugins.SiteVerification;

[JsonConverter(typeof(JsonStringEnumConverter<SiteAction>))]
public enum SiteAction { Continue, Blocked, Verify, Retry }

public readonly record struct FileResponse(int Status, bool Challenge, int? RetryAfterSeconds);
public readonly record struct SiteAssessment(SiteAction Action, int? RetryAfterSeconds = null);
public readonly record struct ListingResponse(int Status, bool Challenge, bool UnexpectedHtml, bool RetryAfter);
public sealed record SiteSolveRequest(string Url, int TimeoutSeconds = 15, string? Script = null, string? Referer = null);
public sealed record SiteSolveResponse(bool Solved, int Status, string Url, string? Html = null, string? Data = null);

public static class SiteVerificationClient
{
    // Existing signed packages refer to this ID even after the project rename.
    public const string Id = "org.daunloader.browseraccess";
    public static readonly ServiceOperation<FileResponse, SiteAssessment> ClassifyFile = new(Id, "classify-file");
    public static readonly ServiceOperation<SiteSolveRequest, SiteSolveResponse> Solve = new(Id, "solve");
    public static readonly HttpRequestOptionsKey<bool> Assessed = new("Daunloader.SiteVerification.Assessed");
    public static readonly HttpRequestOptionsKey<bool> NeedsBrowser = new("Daunloader.SiteVerification.NeedsBrowser");

    /// <summary>Ask the shared solver service to clear a site check in the host browser session.</summary>
    public static async Task<SiteSolveResponse?> SolveAsync(IPluginServices? services, Uri page, string? script,
        CancellationToken token, Uri? referer = null, int timeoutSeconds = 15)
    {
        ArgumentNullException.ThrowIfNull(page);
        token.ThrowIfCancellationRequested();
        if (services == null || !services.Available(Id) || !WebUrl.IsBrowserAddress(page)) return null;
        try
        {
            return await Solve.CallAsync(services,
                new SiteSolveRequest(page.AbsoluteUri, timeoutSeconds, script, referer?.AbsoluteUri), token).ConfigureAwait(false);
        }
        catch (PluginFailureException ex) when (ex.Reason is not PluginFailure.InvalidResponse) { return null; }
        catch (InvalidDataException) { return null; }
    }

    private static bool HasChallenge(HttpResponseMessage response) =>
        response.Headers.TryGetValues("cf-mitigated", out var values) && values.Contains("challenge", StringComparer.OrdinalIgnoreCase);

    public static int? RetryAfterSeconds(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
        return delay is { TotalSeconds: > 0 } ? (int)Math.Min(int.MaxValue, Math.Ceiling(delay.Value.TotalSeconds)) : null;
    }

    public static async Task<SiteAssessment> AssessFileAsync(IPluginServices? services, HttpResponseMessage response,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(response);
        token.ThrowIfCancellationRequested();
        var challenge = HasChallenge(response);
        if (!challenge && response.IsSuccessStatusCode) return new(SiteAction.Continue);
        if (services == null)
        {
            if (challenge) return new(SiteAction.Verify);
            return new((int)response.StatusCode >= 400 ? SiteAction.Blocked : SiteAction.Continue);
        }

        var seconds = RetryAfterSeconds(response);
        var facts = new FileResponse((int)response.StatusCode, challenge, seconds);
        var result = await ClassifyFile.CallAsync(services, facts, token).ConfigureAwait(false);
        if (!Enum.IsDefined(result.Action) || challenge != (result.Action == SiteAction.Verify) ||
            result.RetryAfterSeconds != (result.Action == SiteAction.Retry ? seconds : null))
            throw new PluginFailureException(PluginFailure.InvalidResponse);
        return result;
    }

    // The listing operation also supports clients installed before file assessments were added.
    public static async Task<SiteAction> AssessListingAsync(IPluginServices services, HttpResponseMessage response,
        bool expectsJson, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(response);
        token.ThrowIfCancellationRequested();
        var type = response.Content.Headers.ContentType?.MediaType;
        var facts = new ListingResponse((int)response.StatusCode, HasChallenge(response),
            expectsJson && (string.Equals(type, "text/html", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase)),
            response.Headers.RetryAfter != null);
        if (response.IsSuccessStatusCode && !facts.Challenge && !facts.UnexpectedHtml) return SiteAction.Continue;

        return await services.CallAsync(Id, "assess", JsonSerializer.Serialize(facts), token).ConfigureAwait(false) switch
        {
            "Continue" => SiteAction.Continue,
            "Browser" => SiteAction.Verify,
            "Wait" => SiteAction.Retry,
            _ => throw new PluginFailureException(PluginFailure.InvalidResponse)
        };
    }
}
