// Turns transfer errors into safe log details and decides which failures can be retried.
using System.Net;
using System.Net.Sockets;
using Daunloader.Hosting;
using Daunloader.PluginContracts;
using Microsoft.Data.Sqlite;

namespace Daunloader.Infrastructure;

// Never persist exception text, response bodies or request URLs. Only emit known descriptions and codes.
internal sealed record TransferFailure(string Detail, string Code, bool Transient)
{
    internal const string BrowserRequired = "The file host requires browser interaction.";

    internal static TransferFailure Describe(HttpTransfer transfer, Exception error) =>
        Describe(transfer.Stage, error, transfer.Status);

    internal static TransferFailure Describe(string stage, Exception error, int? transferStatus = null)
    {
        var resolution = error as ResolutionException;
        var cause = resolution is { Issue: ResolutionIssue.Network, InnerException: { } network } ? network : error;
        var http = cause as HttpRequestException;
        var status = (int?)http?.StatusCode ?? resolution?.Status ?? transferStatus;
        var socket = cause as SocketException ?? cause.InnerException as SocketException;
        var code = error switch
        {
            PluginFailureException plugin => $"Plugin.{plugin.Reason}",
            ResolutionException issue => $"Resolver.{issue.Issue}",
            SqliteException db => $"SQLite.{db.SqliteExtendedErrorCode}",
            HttpIOException io => $"HTTP.{io.HttpRequestError}",
            _ => error.GetType().Name
        };
        if (http != null) code += $" network={http.HttpRequestError}";
        if (socket != null) code += $" socket={socket.SocketErrorCode}";
        if (status != null) code += $" http={status}";
        var transient = cause is OperationCanceledException or HttpIOException or SocketException
            or PluginFailureException { Reason: PluginFailure.RateLimited or PluginFailure.Timeout or PluginFailure.Unavailable }
            or ResolutionException { Issue: ResolutionIssue.Timeout or ResolutionIssue.Network }
            or HttpRequestException
        {
            StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or >= HttpStatusCode.InternalServerError
        };
        var reason = cause switch
        {
            ResolutionException { Issue: ResolutionIssue.BrowserRequired }
                or PluginFailureException { Reason: PluginFailure.NeedsBrowser } => BrowserRequired,
            PluginFailureException plugin => plugin.Message,
            ResolutionException { Issue: ResolutionIssue.NoLink } => "The plugin found no direct file link on the host page.",
            ResolutionException { Issue: ResolutionIssue.InvalidResponse } => "The plugin could not read the file host’s response.",
            ResolutionException { Issue: ResolutionIssue.Denied } => "Daunloader blocked the plugin’s request. Check its site permissions.",
            ResolutionException { Issue: ResolutionIssue.Dependency } => "A shared plugin dependency failed. Check installed dependencies.",
            ResolutionException { Issue: ResolutionIssue.WorkerStopped } => "The plugin process stopped before returning a link.",
            ResolutionException { Issue: ResolutionIssue.Network } => "The plugin could not reach the file host.",
            ResolutionException { Issue: ResolutionIssue.Timeout } or OperationCanceledException => "The request timed out.",
            ResolutionException => "The plugin failed while looking up the direct file link.",
            HttpRequestException { StatusCode: { } value } => HttpReason(value),
            HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "DNS could not find the server.",
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "The secure TLS connection failed.",
            HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => "The server response exceeded the allowed size.",
            HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } => "The server closed the connection before the file was complete.",
            _ when socket != null => $"Connection failed ({socket.SocketErrorCode}).",
            HttpRequestException web => $"Server request failed ({web.HttpRequestError}).",
            HttpIOException io => $"Reading the response failed ({io.HttpRequestError}).",
            InvalidDataException { Message: "Missing source" } => "Could not read the saved link. Add this download again.",
            InvalidDataException { Message: "HTTPS required" } => "This download requires HTTPS. Check the link or your settings.",
            InvalidDataException { Message: "Unsafe redirect" } => "Blocked an unsafe download redirect.",
            InvalidDataException { Message: "Too many redirects" } => "The server exceeded the redirect limit.",
            InvalidDataException { Message: "SHA-256 mismatch" } => "The file did not match its SHA-256 checksum.",
            InvalidDataException { Message: "Plugin unavailable" } => "Enable the source plugin and retry.",
            InvalidDataException { Message: "File link unavailable" } => "The plugin did not return a valid HTTPS file link.",
            InvalidDataException { Message: "Non-file response" } => "The host returned a page or JSON instead of a direct file.",
            InvalidDataException { Message: "Empty response" } => "The file host returned an empty response.",
            InvalidDataException { Message: "Invalid resume response" } => "The server’s range or file identifier did not match the saved part.",
            InvalidDataException { Message: "Response too long" } => "The server sent more bytes than it advertised.",
            InvalidDataException { Message: "Response too short" } => "The server sent fewer bytes than it advertised.",
            InvalidDataException { Message: "Unexpected status" } => $"Unexpected HTTP {status} response.",
            IOException { Message: "Insufficient space" } => "Not enough free space. Free some space and retry.",
            IOException { Message: "Linked partial file" } => "The partial file is a symbolic link. Choose another folder.",
            IOException { Message: "Browser interrupted" } => $"The browser stopped the download (WebView2 code {cause.HResult}).",
            IOException { Message: "Browser file changed" } => "The downloaded file changed while being checked.",
            IOException { Message: "Destination exists" } => "The destination already exists. Move it before retrying.",
            PathTooLongException => "The destination path is too long. Choose a shorter folder path.",
            DirectoryNotFoundException => "The download folder or drive is unavailable.",
            FileNotFoundException => "The file is missing from the download folder.",
            UnauthorizedAccessException => "Access denied. Check permissions on the download folder.",
            IOException io when OperatingSystem.IsWindows() && (io.HResult & 0xffff) is 32 or 33 => "Another program has locked the file.",
            IOException io when OperatingSystem.IsWindows() && (io.HResult & 0xffff) is 39 or 112 => "The destination drive is full.",
            IOException io when OperatingSystem.IsWindows() && (io.HResult & 0xffff) is 80 or 183 => "The destination file already exists.",
            SqliteException db => $"Could not save download progress (SQLite {db.SqliteExtendedErrorCode}).",
            _ => $"Operation failed ({error.GetType().Name}, 0x{error.HResult:X8})."
        };
        if (resolution?.Status is { } response) reason += $" (HTTP {response})";
        return new($"{stage} - {reason}", $"{code} hresult=0x{cause.HResult:X8}", transient);
    }

    private static string HttpReason(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Forbidden => "The host refused access (HTTP 403).",
        HttpStatusCode.NotFound or HttpStatusCode.Gone => $"The file link is unavailable (HTTP {(int)status}).",
        HttpStatusCode.TooManyRequests => "The host is rate limiting requests (HTTP 429). Wait before retrying.",
        HttpStatusCode.RequestedRangeNotSatisfiable => "The server rejected the resume position (HTTP 416).",
        _ => $"Server returned HTTP {(int)status}."
    };
}
