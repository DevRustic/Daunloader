// Checks plugin web requests against allowed domains and filters the response headers.
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Hosting;

internal static class NetworkBroker
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = ConnectAsync
    })
    { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4 << 20 };

    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, token).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(addresses.Where(Public).ToArray(), endpoint.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static bool Public(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16) return bytes[0] is >= 0x20 and < 0x40;
        return bytes[0] is not (0 or 10 or 127 or >= 224)
            && !(bytes[0] == 169 && bytes[1] == 254 || bytes[0] == 192 && bytes[1] == 168 ||
                bytes[0] == 172 && bytes[1] is >= 16 and < 32 || bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }

    internal static bool Allowed(PluginAccess? access, Uri url) =>
        WebUrl.IsPublicHttps(url) && access?.Domains.Contains(url.IdnHost, StringComparer.OrdinalIgnoreCase) == true;

    internal static bool BrowserAllowed(PluginAccess? access, Uri url) =>
        access?.Browser == true && WebUrl.IsBrowserAddress(url);

    internal static async Task<WebResponse> SendAsync(PluginAccess? access, WebRequest call, CancellationToken token)
    {
        if (!Uri.TryCreate(call.Url, UriKind.Absolute, out var url) || !Allowed(access, url)
            || call.Method is not ("GET" or "POST") || call.Data?.Length > 256 << 10) throw new InvalidDataException();
        using var request = new HttpRequestMessage(new HttpMethod(call.Method), url);
        if (call.Data != null)
        {
            request.Content = new ByteArrayContent(call.Data);
            if (call.ContentType != null) request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(call.ContentType);
        }
        foreach (var (key, values) in call.Headers)
        {
            if (key.ToUpperInvariant() is "ACCEPT" or "AUTHORIZATION" or "CLIENT-ID" or "X-WEBAPI-KEY" or "HX-REQUEST" or "REFERER" or "USER-AGENT" or "ORIGIN" or "COOKIE")
                request.Headers.Add(key, values);
        }
        if (!request.Headers.Contains("Cookie") && HostBrowser.CookieHeader(url) is { } cookie)
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (HostBrowser.UserAgentFor(url) is { } agent)
        {
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", agent);
        }
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        var headers = ResponseHeaders(response.Headers);
        return new((int)response.StatusCode, headers, await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false),
            response.Content.Headers.ContentType?.ToString());
    }

    internal static Dictionary<string, string[]> ResponseHeaders(HttpResponseHeaders headers)
    {
        var allowed = headers.Where(h => h.Key.ToUpperInvariant() is "RETRY-AFTER" or "LOCATION" or "HX-REDIRECT")
            .ToDictionary(h => h.Key, h => h.Value.ToArray());
        if (headers.TryGetValues("cf-mitigated", out var values) && values.Contains("challenge", StringComparer.OrdinalIgnoreCase))
            allowed["cf-mitigated"] = ["challenge"];
        return allowed;
    }
}
