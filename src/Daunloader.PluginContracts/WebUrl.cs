// Shared checks for public HTTPS addresses used by plugins, the host and the hidden browser.
namespace Daunloader.PluginContracts;

public static class WebUrl
{
    /// <summary>A normal public HTTPS address with no credentials or custom port.</summary>
    public static bool IsPublicHttps(Uri? url) =>
        url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, HostNameType: UriHostNameType.Dns } &&
        url.Host.Contains('.') && !url.IsLoopback && !url.Host.EndsWith(".local", StringComparison.Ordinal);

    /// <summary>A public HTTPS address within the limits accepted by the host browser.</summary>
    public static bool IsBrowserAddress(Uri? url) =>
        IsPublicHttps(url) && url!.AbsoluteUri.Length <= 2048 && !url.AbsoluteUri.Any(char.IsControl);
}
