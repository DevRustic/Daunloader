// Lets a trusted plugin ask the host browser to load a page and keep its cookies.
namespace Daunloader.PluginContracts;

public sealed record BrowserRequest(string Url, int TimeoutSeconds = 15)
{
    /// <summary>Optional expression run after the page is ready. A promise can return a string result.
    /// Return __wait__ to poll again or __next__ to wait for a navigation and run again.</summary>
    public string? Script { get; init; }

    /// <summary>Optional expression returning true when the page is ready. Polled until true or timeout.</summary>
    public string? WaitFor { get; init; }

    /// <summary>Optional page to visit first, then follow Url in the same browser session.</summary>
    public string? Referer { get; init; }
}

public sealed record BrowserCookie(string Name, string Value, string Domain, string Path,
    bool HttpOnly, bool Secure, DateTimeOffset? Expires);

/// <summary>The host keeps cookies and the user-agent. The reply carries page state and optional script data.</summary>
public sealed record BrowserReply(bool Solved, int Status, string Url, string Html, string UserAgent,
    BrowserCookie[] Cookies)
{
    public string Data { get; init; } = "";
}

/// <summary>Optional host capability exposed to plugins that declare browser access.</summary>
public interface IBrowserAccess
{
    Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken);
}
