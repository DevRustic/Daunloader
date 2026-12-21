// Lets the host share a cleared browser session with plugins and direct transfers.
using System.Text;
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

public interface IBrowserHost : IDisposable
{
    Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken);
    IReadOnlyList<BrowserCookie> CookiesFor(Uri uri);
    string? UserAgent { get; }
}

public static class HostBrowser
{
    private static IBrowserHost? current;

    public static bool Available => Volatile.Read(ref current) != null;

    public static void Install(IBrowserHost? host)
    {
        var previous = Interlocked.Exchange(ref current, host);
        if (!ReferenceEquals(previous, host)) previous?.Dispose();
    }

    internal static Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken)
    {
        var host = Volatile.Read(ref current) ?? throw new PluginFailureException(PluginFailure.NeedsBrowser);
        return host.BrowseAsync(request, cancellationToken);
    }

    internal static IReadOnlyList<BrowserCookie> CookiesFor(Uri uri) =>
        Volatile.Read(ref current)?.CookiesFor(uri) ?? [];

    internal static string? CookieHeader(Uri uri)
    {
        var cookies = CookiesFor(uri);
        if (cookies.Count == 0) return null;
        var header = new StringBuilder();
        foreach (var cookie in cookies)
        {
            if (cookie.Name.Length == 0 || cookie.Name.Any(c => c is ';' or '=' or '\r' or '\n') ||
                cookie.Value.Any(c => c is '\r' or '\n')) continue;
            if (header.Length > 0) header.Append("; ");
            if (header.Length + cookie.Name.Length + cookie.Value.Length + 2 > 8192) break;
            header.Append(cookie.Name).Append('=').Append(cookie.Value);
        }
        return header.Length == 0 ? null : header.ToString();
    }

    internal static string? UserAgentFor(Uri uri) =>
        CookieHeader(uri) == null ? null : Volatile.Read(ref current)?.UserAgent;
}
