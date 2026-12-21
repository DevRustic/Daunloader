// Hosts the real site in a private Windows browser. No browser data crosses into a plugin.
#if WINDOWS_WEBVIEW
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace Daunloader.Desktop;

internal sealed class WindowsSiteView : NativeControlHost, ISiteView
{
    private readonly string cache;
    private readonly TaskCompletionSource<nint> parent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CoreWebView2Controller? controller;
    private Uri? page;
    private readonly Dictionary<ulong, Uri> navigations = [];
    private bool disposed;
    private bool clicked;

    public Control View => this;
    public event Action<BrowserFile>? Offered;
    public event Action<Uri, int, int>? NavigationFinished;
    public event Action? LeavePage;
    public event Action<string>? Problem;

    public WindowsSiteView(string cache)
    {
        this.cache = cache;
        Focusable = true;
        SizeChanged += (_, _) => Resize();
        GotFocus += (_, _) => controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle container)
    {
        var handle = base.CreateNativeControlCore(container);
        parent.TrySetResult(handle.Handle);
        return handle;
    }

    public async Task OpenAsync(Uri address, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (controller == null) await InitializeAsync(token);
        token.ThrowIfCancellationRequested();
        clicked = false;
        page = address;
        controller!.CoreWebView2.Navigate(address.AbsoluteUri);
    }

    internal async Task<CoreWebView2> InitializeAsync(CancellationToken token)
    {
        if (controller == null)
        {
            var window = await parent.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder:
                Path.Combine(cache, "SiteVerification"));
            token.ThrowIfCancellationRequested();
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            var created = await environment.CreateCoreWebView2ControllerAsync(window, options);
            if (disposed || token.IsCancellationRequested)
            {
                created.Close();
                throw new OperationCanceledException(token);
            }
            controller = created;
            Configure(created.CoreWebView2);
            Resize();
            created.IsVisible = true;
        }

        return controller.CoreWebView2;
    }

    private void Resize()
    {
        if (controller == null) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        controller.Bounds = new System.Drawing.Rectangle(0, 0,
            (int)Math.Round(Bounds.Width * scale), (int)Math.Round(Bounds.Height * scale));
    }

    private void Configure(CoreWebView2 browser)
    {
        var settings = browser.Settings;
        settings.AreHostObjectsAllowed = settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = settings.AreDefaultContextMenusEnabled = false;
        settings.IsGeneralAutofillEnabled = settings.IsPasswordAutosaveEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = settings.AreBrowserAcceleratorKeysEnabled = false;
        browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        browser.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        browser.NavigationStarting += (_, e) =>
        {
            if (page != null && Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && VerificationDialog.OnSite(page, uri))
            {
                navigations.TryAdd(e.NavigationId, page);
                if (e.IsUserInitiated && !e.IsRedirected && uri != page) clicked = true;
                return;
            }
            e.Cancel = true;
            Problem?.Invoke("The site tried to open another domain.");
        };
        browser.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (e.IsUserInitiated && page != null && Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)
                && VerificationDialog.OnSite(page, uri))
            {
                clicked = true;
                Dispatcher.UIThread.Post(() => controller?.CoreWebView2.Navigate(uri.AbsoluteUri));
            }
        };
        browser.NavigationCompleted += (_, e) =>
        {
            if (navigations.Remove(e.NavigationId, out var requested))
                NavigationFinished?.Invoke(requested, e.HttpStatusCode, e.IsSuccess ? 0 : (int)e.WebErrorStatus);
            if (!e.IsSuccess && e.WebErrorStatus is not (CoreWebView2WebErrorStatus.OperationCanceled or CoreWebView2WebErrorStatus.ConnectionAborted))
                Problem?.Invoke("The page couldn’t load. Try opening it in your browser.");
        };
        browser.DownloadStarting += OnDownload;
        controller!.MoveFocusRequested += (_, e) =>
        {
            e.Handled = true;
            Dispatcher.UIThread.Post(() => LeavePage?.Invoke());
        };
    }

    private void OnDownload(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Handled = true;
        e.Cancel = true;
        var download = e.DownloadOperation;
        if (disposed || Offered == null || !Uri.TryCreate(download.Uri, UriKind.Absolute, out var source)) return;
        if (download.MimeType is "text/html" or "application/xhtml+xml" or "application/json")
        {
            Problem?.Invoke("The site returned a page instead of a file.");
            return;
        }

        var pending = e.GetDeferral();
        var fromClick = clicked;
        clicked = false;
        // Finish the native event before starting queue work or showing another page.
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed || Offered == null) { Reject(); return; }
            Offered(new BrowserFile(source, Path.GetFileName(e.ResultFilePath), Reject, SaveAsync, fromClick));
        });

        void Reject()
        {
            if (!disposed) pending.Complete();
        }

        async Task SaveAsync(string path, IProgress<long> progress, CancellationToken token)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Update(object? _, object args) => progress.Report(download.BytesReceived);
            void Changed(object? _, object args)
            {
                if (download.State == CoreWebView2DownloadState.Completed) done.TrySetResult();
                else if (download.State == CoreWebView2DownloadState.Interrupted)
                {
                    var reason = download.InterruptReason;
                    done.TrySetException(reason switch
                    {
                        CoreWebView2DownloadInterruptReason.FileNoSpace => new IOException("Insufficient space"),
                        CoreWebView2DownloadInterruptReason.FileAccessDenied => new UnauthorizedAccessException(),
                        _ => new IOException("Browser interrupted", (int)reason)
                    });
                }
            }

            try
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    download.BytesReceivedChanged += Update;
                    download.StateChanged += Changed;
                    e.ResultFilePath = path;
                    e.Cancel = false;
                }
                finally { pending.Complete(); }

                using var registration = token.Register(() =>
                {
                    // Shutdown may be waiting on the UI thread. Release the worker independently.
                    Dispatcher.UIThread.Post(() =>
                    {
                        try { if (!disposed) download.Cancel(); }
                        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                        {
                            // The browser process may have already exited.
                        }
                    });
                    done.TrySetCanceled(token);
                });
                await done.Task.ConfigureAwait(false);
            }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (disposed) return;
                    download.BytesReceivedChanged -= Update;
                    download.StateChanged -= Changed;
                });
            }
        }
    }

    public void Dispose()
    {
        disposed = true;
        controller?.Close();
        controller = null;
    }
}
#endif
