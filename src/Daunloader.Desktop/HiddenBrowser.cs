// Runs a hidden WebView2 session and shares its cookies with the host.
#if WINDOWS_WEBVIEW
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Threading;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;
using Microsoft.Web.WebView2.Core;

namespace Daunloader.Desktop;

internal sealed class HiddenBrowser(string cache) : IBrowserHost
{
    private const string ResultMarker = "__daunloaderBrowserResult";
    private const int ToolWindowStyle = 0x00000080;
    private const int NoActivateStyle = 0x08000000;
    private const int IdleCloseSeconds = 20;
    private const string StateScript = """
        (() => JSON.stringify({
          href: location.href,
          ready: document.readyState,
          ua: navigator.userAgent || '',
          length: document.documentElement ? 1 : 0
        }))()
        """;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Lock cookiesLock = new();
    private readonly Dictionary<string, BrowserCookie> cookies = new(StringComparer.Ordinal);
    private CoreWebView2Environment? environment;
    private CoreWebView2Controller? controller;
    private CoreWebView2? browser;
    private nint hwnd;
    private string? userAgent;
    private int lastStatus;
    private int lastError;
    private int navigationCount;
    private string lastDownload = "";
    private CancellationTokenSource? idleTimer;
    private int activeBrowses;
    internal bool Busy => activeBrowses > 0;
    private bool browserFailed;
    private bool disposed;

    public string? UserAgent => Volatile.Read(ref userAgent);

    public Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = new TaskCompletionSource<BrowserReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => result.TrySetCanceled(cancellationToken));
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var reply = await BrowseCoreAsync(request, cancellationToken).ConfigureAwait(true);
                result.TrySetResult(reply);
            }
            catch (OperationCanceledException)
            {
                result.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.TrySetException(ex);
            }
        });
        return result.Task;
    }

    public IReadOnlyList<BrowserCookie> CookiesFor(Uri uri)
    {
        if (uri is not { IsAbsoluteUri: true }) return [];
        var now = DateTimeOffset.UtcNow;
        lock (cookiesLock)
        {
            List<BrowserCookie> matching = [];
            foreach (var cookie in cookies.Values)
            {
                if (cookie.Expires is { } expires && expires <= now) continue;
                if (Matches(cookie, uri)) matching.Add(cookie);
            }
            return matching;
        }
    }

    private async Task<BrowserReply> BrowseCoreAsync(BrowserRequest request, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var target) || !WebUrl.IsBrowserAddress(target))
            throw new PluginFailureException(PluginFailure.InvalidResponse);
        var timeout = Math.Clamp(request.TimeoutSeconds, 1, 30);
        activeBrowses++;
        CancelIdleClose();
        var entered = false;
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(true);
            entered = true;
            await EnsureBrowserAsync(token).ConfigureAwait(true);
            var web = browser!;
            lastStatus = 0;
            lastError = 0;
            lastDownload = "";
            if (Uri.TryCreate(request.Referer, UriKind.Absolute, out var referer) && WebUrl.IsBrowserAddress(referer) &&
                !SameSiteHost(target, referer))
            {
                // Visit the approved page first, then follow the link in the same session.
                web.Navigate(referer.AbsoluteUri);
                var refererDeadline = DateTime.UtcNow.AddSeconds(Math.Min(10, timeout));
                while (DateTime.UtcNow < refererDeadline)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Delay(300, token).ConfigureAwait(true);
                    var visited = await ReadStateAsync(web).ConfigureAwait(true);
                    if (visited == null || visited.Ready != "complete" || lastStatus == 0) continue;
                    if (!await ConditionMetAsync(web, request.WaitFor).ConfigureAwait(true)) continue;
                    break;
                }
                lastStatus = 0;
                lastError = 0;
                lastDownload = "";
                await web.ExecuteScriptAsync("location.href = " + JsonSerializer.Serialize(target.AbsoluteUri)).ConfigureAwait(true);
            }
            else
            {
                web.Navigate(target.AbsoluteUri);
            }

            var deadline = DateTime.UtcNow.AddSeconds(timeout);
            var loaded = false;
            var finalUrl = target.AbsoluteUri;
            while (DateTime.UtcNow < deadline)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(300, token).ConfigureAwait(true);
                var state = await ReadStateAsync(web).ConfigureAwait(true);
                if (state == null) continue;
                if (state.UserAgent.Length > 0) Volatile.Write(ref userAgent, state.UserAgent);
                if (Uri.TryCreate(state.Href, UriKind.Absolute, out var currentUrl)) finalUrl = currentUrl.AbsoluteUri;
                if (state.Ready != "complete" || lastStatus == 0) continue;
                var ready = await ConditionMetAsync(web, request.WaitFor).ConfigureAwait(true);
                if (lastStatus is >= 200 and < 400 && ready)
                {
                    loaded = true;
                    break;
                }
                if (lastStatus is 401 or 403 or 429 or 503 && state.Length > 0 && ready)
                {
                    break;
                }
                if (lastError != 0 && lastStatus == 0) break;
            }

            var html = loaded ? await ReadHtmlAsync(web).ConfigureAwait(true) : "";
            var data = "";
            if (loaded && request.Script is { Length: > 0 } script)
            {
                var scriptDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(request.TimeoutSeconds, 10, 30));
                data = await RunScriptAsync(web, script, scriptDeadline, token).ConfigureAwait(true);
                if (data.Length == 0 && lastDownload.Length > 0) data = lastDownload;
            }
            await CaptureCookiesAsync(target, finalUrl).ConfigureAwait(true);
            if (Volatile.Read(ref userAgent) == null)
            {
                try
                {
                    var agent = await EvalStringAsync(web, "navigator.userAgent").ConfigureAwait(true);
                    if (agent.Length > 0) Volatile.Write(ref userAgent, agent);
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            }
            return new(loaded, lastStatus, finalUrl, html, Volatile.Read(ref userAgent) ?? "", [])
            {
                Data = data
            };
        }
        finally
        {
            if (entered) gate.Release();
            activeBrowses--;
            if (activeBrowses == 0) ScheduleIdleClose();
        }
    }

    private void ScheduleIdleClose()
    {
        CancelIdleClose();
        if (disposed || controller == null) return;
        var source = new CancellationTokenSource();
        idleTimer = source;
        _ = CloseWhenIdleAsync(source);
    }

    private async Task CloseWhenIdleAsync(CancellationTokenSource source)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(IdleCloseSeconds), source.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (disposed || !ReferenceEquals(idleTimer, source)) return;
        idleTimer = null;
        source.Dispose();
        CloseNative();
    }

    private void CancelIdleClose()
    {
        var source = idleTimer;
        idleTimer = null;
        if (source == null) return;
        source.Cancel();
        source.Dispose();
    }

    private static async Task<bool> ConditionMetAsync(CoreWebView2 web, string? condition)
    {
        if (string.IsNullOrEmpty(condition)) return true;
        try
        {
            var raw = await web.ExecuteScriptAsync(condition).ConfigureAwait(true);
            return raw == "true";
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException) { return false; }
    }

    private async Task EnsureBrowserAsync(CancellationToken token)
    {
        if (browserFailed)
        {
            CloseNative();
            browserFailed = false;
        }
        if (controller != null) return;
        if (hwnd == 0)
        {
            // A tool window stays out of the taskbar and Alt+Tab even though WebView2 needs it visible.
            hwnd = CreateWindowExW(ToolWindowStyle | NoActivateStyle, "STATIC", "DaunloaderHiddenBrowser", 0x00CF0000,
                -32000, -32000, 1280, 900, 0, 0, GetModuleHandleW(null), 0);
            if (hwnd == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            _ = ShowWindow(hwnd, 4);
        }
        environment ??= await CoreWebView2Environment.CreateAsync(null, Path.Combine(cache, "Browser"),
            new CoreWebView2EnvironmentOptions("--disable-blink-features=AutomationControlled")).ConfigureAwait(true);
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        var created = await environment.CreateCoreWebView2ControllerAsync(hwnd, options).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        controller = created;
        browser = created.CoreWebView2;
        Configure(browser);
        RestoreCookies(browser);
        created.Bounds = new System.Drawing.Rectangle(0, 0, 1280, 900);
        created.IsVisible = true;
    }

    private void RestoreCookies(CoreWebView2 web)
    {
        List<BrowserCookie> saved;
        var now = DateTimeOffset.UtcNow;
        lock (cookiesLock)
            saved = cookies.Values.Where(c => c.Expires is not { } expires || expires > now).ToList();
        if (saved.Count == 0) return;
        var manager = web.CookieManager;
        foreach (var cookie in saved)
        {
            try
            {
                var restored = manager.CreateCookie(cookie.Name, cookie.Value, cookie.Domain, cookie.Path);
                restored.IsHttpOnly = cookie.HttpOnly;
                restored.IsSecure = cookie.Secure;
                if (cookie.Expires is { } expires) restored.Expires = expires.LocalDateTime;
                manager.AddOrUpdateCookie(restored);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
        }
    }

    private void Configure(CoreWebView2 web)
    {
        var settings = web.Settings;
        settings.AreHostObjectsAllowed = settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = settings.AreDefaultContextMenusEnabled = false;
        settings.IsGeneralAutofillEnabled = settings.IsPasswordAutosaveEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = settings.AreBrowserAcceleratorKeysEnabled = false;
        web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        web.NavigationStarting += (_, _) =>
        {
            navigationCount++;
            lastStatus = 0;
            lastError = 0;
        };
        web.NavigationCompleted += (_, e) =>
        {
            lastStatus = e.HttpStatusCode;
            lastError = e.IsSuccess ? 0 : (int)e.WebErrorStatus;
        };
        web.DownloadStarting += (_, e) =>
        {
            // Keep the download target and cancel the transfer. The plugin downloads the file itself.
            lastDownload = e.DownloadOperation.Uri;
            e.Cancel = true;
            e.Handled = true;
        };
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.ProcessFailed += (_, _) => browserFailed = true;
    }

    private static async Task<PageState?> ReadStateAsync(CoreWebView2 web)
    {
        string text;
        try { text = await EvalStringAsync(web, StateScript).ConfigureAwait(true); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException) { return null; }
        if (text.Length == 0) return null;
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return new(Field(root, "href"), Field(root, "ready"), Field(root, "ua"),
                root.TryGetProperty("length", out var length) && length.TryGetInt32(out var n) ? n : 0);
        }
        catch (JsonException) { return null; }
    }

    private static async Task<string> ReadHtmlAsync(CoreWebView2 web)
    {
        try
        {
            var html = await EvalStringAsync(web,
                "document.documentElement ? document.documentElement.outerHTML.slice(0, 300000) : ''").ConfigureAwait(true);
            return html.Length <= 300000 ? html : html[..300000];
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException) { return ""; }
    }

    // Scripts can return __wait__ to poll again or __next__ to wait for a navigation and run again.
    private async Task<string> RunScriptAsync(CoreWebView2 web, string script, DateTime deadline, CancellationToken token)
    {
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            if (lastDownload.Length > 0) return lastDownload;
            var beforeNavigation = navigationCount;
            var value = await RunScriptOnceAsync(web, script, deadline, token).ConfigureAwait(true);
            if (value == "__next__")
            {
                var started = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < started && DateTime.UtcNow < deadline && lastDownload.Length == 0 &&
                       navigationCount == beforeNavigation)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Delay(150, token).ConfigureAwait(true);
                }
                var settled = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < settled && DateTime.UtcNow < deadline && lastDownload.Length == 0 &&
                       navigationCount != beforeNavigation && lastStatus == 0)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Delay(150, token).ConfigureAwait(true);
                }
                if (lastDownload.Length > 0) return lastDownload;
                continue;
            }
            if (value == "__wait__")
            {
                await Task.Delay(250, token).ConfigureAwait(true);
                continue;
            }
            return value;
        }
        return lastDownload;
    }

    private static async Task<string> RunScriptOnceAsync(CoreWebView2 web, string script, DateTime limit, CancellationToken token)
    {
        const string marker = ResultMarker;
        // Synchronous results are returned directly so a click that starts a navigation still returns its value.
        var wrapper = $$"""
            (() => {
              globalThis.{{marker}} = null;
              try {
                const value = ({{script}});
                if (value && typeof value.then === 'function') {
                  Promise.resolve(value).then(
                    result => { globalThis.{{marker}} = JSON.stringify({ ok: true, value: result == null ? '' : String(result) }); },
                    error => { globalThis.{{marker}} = JSON.stringify({ ok: false, error: String(error) }); });
                  return '';
                }
                return JSON.stringify({ ok: true, value: value == null ? '' : String(value) });
              } catch (e) {
                return JSON.stringify({ ok: false, error: String(e) });
              }
            })()
            """;
        try
        {
            var raw = await web.ExecuteScriptAsync(wrapper).ConfigureAwait(true);
            if (raw is not ("null" or ""))
            {
                var direct = JsonSerializer.Deserialize<string>(raw) ?? "";
                if (direct.Length > 0) return ParseScriptResult(direct);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException) { return ""; }
        var deadline = DateTime.UtcNow.AddSeconds(10);
        if (limit < deadline) deadline = limit;
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(100, token).ConfigureAwait(true);
            var raw = await EvalStringAsync(web, "globalThis." + marker).ConfigureAwait(true);
            if (raw.Length == 0) continue;
            return ParseScriptResult(raw);
        }
        return "";
    }

    private static string ParseScriptResult(string raw)
    {
        try
        {
            using var json = JsonDocument.Parse(raw);
            var value = json.RootElement.TryGetProperty("value", out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString() ?? "" : "";
            return value.Length <= 65536 ? value : value[..65536];
        }
        catch (JsonException) { return ""; }
    }

    private static async Task<string> EvalStringAsync(CoreWebView2 web, string script)
    {
        var raw = await web.ExecuteScriptAsync(script).ConfigureAwait(true);
        if (raw == "null" || raw.Length == 0) return "";
        var value = JsonSerializer.Deserialize<string>(raw);
        return value ?? "";
    }

    private static string Field(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private async Task CaptureCookiesAsync(Uri target, string finalUrl)
    {
        List<BrowserCookie> captured = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in new[] { target.AbsoluteUri, finalUrl }.Distinct(StringComparer.Ordinal))
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https") continue;
            try
            {
                foreach (var cookie in await browser!.CookieManager.GetCookiesAsync(uri.AbsoluteUri).ConfigureAwait(true))
                {
                    var converted = Convert(cookie);
                    var key = Key(converted.Domain, converted.Path, converted.Name);
                    if (seen.Add(key)) captured.Add(converted);
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
        }
        lock (cookiesLock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var cookie in captured)
            {
                var key = Key(cookie.Domain, cookie.Path, cookie.Name);
                if (cookie.Expires is { } expires && expires <= now) cookies.Remove(key);
                else cookies[key] = cookie;
            }
        }
    }

    private static BrowserCookie Convert(CoreWebView2Cookie cookie)
    {
        DateTimeOffset? expires = null;
        if (!cookie.IsSession && cookie.Expires != DateTime.MinValue)
        {
            try
            {
                var utc = cookie.Expires.Kind == DateTimeKind.Local
                    ? cookie.Expires.ToUniversalTime() : DateTime.SpecifyKind(cookie.Expires, DateTimeKind.Utc);
                expires = new DateTimeOffset(utc);
            }
            catch (ArgumentOutOfRangeException) { }
        }
        return new(cookie.Name, cookie.Value, cookie.Domain, cookie.Path, cookie.IsHttpOnly, cookie.IsSecure, expires);
    }

    private static string Key(string domain, string path, string name) =>
        domain.ToLowerInvariant() + "|" + path + "|" + name;

    private static bool Matches(BrowserCookie cookie, Uri uri)
    {
        var host = uri.IdnHost;
        var domain = cookie.Domain.TrimStart('.');
        if (domain.Length == 0) return false;
        if (cookie.Domain.StartsWith('.'))
        {
            if (!host.Equals(domain, StringComparison.OrdinalIgnoreCase) &&
                !host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) return false;
        }
        else if (!host.Equals(domain, StringComparison.OrdinalIgnoreCase)) return false;
        if (cookie.Secure && uri.Scheme != "https") return false;
        var path = uri.AbsolutePath.Length == 0 ? "/" : uri.AbsolutePath;
        var cookiePath = cookie.Path.Length == 0 ? "/" : cookie.Path;
        if (!path.StartsWith(cookiePath, StringComparison.Ordinal)) return false;
        if (!cookiePath.EndsWith('/') && path.Length > cookiePath.Length && path[cookiePath.Length] != '/') return false;
        return cookie.Expires is not { } expires || expires > DateTimeOffset.UtcNow;
    }

    private static bool SameSiteHost(Uri first, Uri second) =>
        first.IdnHost.Equals(second.IdnHost, StringComparison.OrdinalIgnoreCase) ||
        first.IdnHost.EndsWith("." + second.IdnHost, StringComparison.OrdinalIgnoreCase) ||
        second.IdnHost.EndsWith("." + first.IdnHost, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lock (cookiesLock) cookies.Clear();
        if (Dispatcher.UIThread.CheckAccess())
        {
            CancelIdleClose();
            CloseNative();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                CancelIdleClose();
                CloseNative();
            });
        }
    }

    private void CloseNative()
    {
        try { controller?.Close(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        controller = null;
        browser = null;
        environment = null;
        if (hwnd != 0)
        {
            _ = DestroyWindow(hwnd);
            hwnd = 0;
        }
    }

    private sealed record PageState(string Href, string Ready, string UserAgent, int Length);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? module);
}
#endif
