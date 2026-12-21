// Match downloads from the visible site to files the user already selected for this package.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

internal sealed class BrowserFile(Uri source, string name, Action reject,
    Func<string, IProgress<long>, CancellationToken, Task> save, bool fromClick = false)
{
    internal Uri Source => source;
    internal string Name => name;
    internal bool FromClick => fromClick;
    internal bool Started { get; private set; }

    internal void Reject()
    {
        if (!Started) reject();
    }

    internal Task SaveAsync(string path, IProgress<long> progress, CancellationToken token)
    {
        Started = true;
        return save(path, progress, token);
    }
}

internal interface ISiteView : IDisposable
{
    Control View { get; }
    event Action<BrowserFile>? Offered;
    event Action<Uri, int, int>? NavigationFinished;
    event Action? LeavePage;
    event Action<string>? Problem;
    Task OpenAsync(Uri page, CancellationToken token);
}

public sealed partial class VerificationDialog : Window
{
    private readonly CancellationToken token;
    private readonly DownloadJob[] files = [];
    private readonly HashSet<string> claimed = [];
    private readonly ISiteView? browser;
    private readonly Action<Uri>? external;
    private readonly Func<DownloadJob, BrowserFile, CancellationToken, Task<bool>>? run;
    private readonly Func<int>? slots;
    private readonly Func<DownloadJob, bool>? eligible;
    private readonly RecoveryLog? log;
    private int index;
    private int active;

    public VerificationDialog()
    {
        InitializeComponent();
        var lifetime = new CancellationTokenSource();
        token = lifetime.Token;
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            browser?.Dispose();
            lifetime.Dispose();
        };
    }

    internal VerificationDialog(DownloadJob[] files, ISiteView? browser, Action<Uri> external,
        Func<DownloadJob, BrowserFile, CancellationToken, Task<bool>> run,
        Func<int> slots, Func<DownloadJob, bool> eligible, RecoveryLog? log = null) : this()
    {
        this.files = files;
        this.log = log;
        this.browser = browser;
        this.external = external;
        this.run = run;
        this.slots = slots;
        this.eligible = eligible;
        if (browser != null)
        {
            PageHost.Content = browser.View;
            browser.Offered += OfferFile;
            browser.NavigationFinished += (page, status, error) =>
            {
                if (Array.Find(files, file => file.Source == page) is { } job)
                    log?.RecordNavigation(job, status, error);
            };
            browser.LeavePage += () => CloseButton.Focus();
            browser.Problem += problem => Message.Text = problem;
        }
        Opened += async (_, _) => await ShowFileAsync(0);
    }

    internal static bool OnSite(Uri page, Uri address) =>
        WebUrl.IsPublicHttps(address) && (page.IdnHost == address.IdnHost ||
            address.IdnHost.EndsWith("." + page.IdnHost, StringComparison.OrdinalIgnoreCase));

    private async Task ShowFileAsync(int next)
    {
        index = next;
        var job = files[index];
        Site.Text = job.Source!.IdnHost;
        FileLabel.Text = job.Name;
        PartNumber.Text = files.Length > 1 ? $"{index + 1} of {files.Length}" : "";
        NextButton.IsVisible = false;
        External.IsVisible = true;
        if (!eligible!(job))
        {
            Message.Text = "This file is no longer waiting for the site. Check Downloads.";
            External.IsVisible = false;
            return;
        }
        Message.Text = "Choose Download on the site. Daunloader will track the file in Downloads.";
        if (browser != null)
        {
            try
            {
                await browser.OpenAsync(job.Source, token);
                log?.Record(LogEvent.BrowserPageOpened, job);
                Placeholder.IsVisible = false;
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!IsVisible) return;
                PageHost.IsVisible = false;
            }
        }
        Placeholder.IsVisible = true;
        Placeholder.Text = "The in-app browser is unavailable. Open the site in your browser to download this file.";
        Message.Text = "Files saved outside Daunloader stay outside this queue.";
        External.Focus();
    }

    private int NextPending() => Array.FindIndex(files, f => !claimed.Contains(f.Id) && eligible!(f));

    private async void OfferFile(BrowserFile file)
    {
        var current = files[index];
        var job = Array.Find(files, f => f.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase));
        var onSite = OnSite(current.Source!, file.Source);
        if (!IsVisible || WindowState == WindowState.Minimized || job == null ||
            !onSite || !eligible!(job) || !claimed.Add(job.Id))
        {
            file.Reject();
            if (job == null || !onSite)
            {
                log?.Record(onSite ? LogEvent.BrowserNameMismatch : LogEvent.BrowserHostMismatch, current);
                Message.Text = onSite ? "The filename didn’t match any selected part." : "Blocked a file from a different site.";
            }
            return;
        }

        active++;
        CloseButton.Content = "Back to queue";
        var saved = false;
        try
        {
            // Let WebView hold its offer while another part occupies the last transfer slot.
            while (slots!() == 0)
            {
                Message.Text = "Waiting for an open download slot. Check your schedule in Settings.";
                await Task.Delay(300, token);
                if (!eligible!(job)) return;
            }

            var transfer = run!(job, file, token);
            if (file.Started && job == files[index])
            {
                Message.Text = "In Downloads. You can return to the queue while the file transfers.";
                External.IsVisible = false;
                if (NextPending() < 0)
                {
                    if (Owner is MainWindow) WindowState = WindowState.Minimized;
                }
                else
                {
                    // Give one click time to offer multiple files before changing the visible page.
                    if (file.FromClick) Advance(job, afterClick: true);
                    else NextButton.IsVisible = true;
                }
            }
            saved = await transfer;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            active--;
            file.Reject();
            if (!saved) claimed.Remove(job.Id);
            if (!token.IsCancellationRequested)
            {
                CloseButton.Content = active == 0 ? "Close" : "Back to queue";
                if (active == 0 && (NextPending() < 0 || WindowState == WindowState.Minimized)) Close();
                else if (!saved)
                {
                    Message.Text = $"Couldn’t finish {job.Name}. Check Downloads and the event log.";
                    NextButton.IsVisible = claimed.Contains(files[index].Id) && NextPending() >= 0;
                    External.IsVisible = true;
                }
            }
        }
    }

    private async void Advance(DownloadJob current, bool afterClick = false)
    {
        if (afterClick) await Task.Delay(250);
        if (token.IsCancellationRequested || current != files[index] || !claimed.Contains(current.Id)) return;
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            NextButton.IsVisible = NextPending() >= 0;
            return;
        }
        var next = NextPending();
        if (next >= 0) await ShowFileAsync(next);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (active == 0 || e.CloseReason != WindowCloseReason.WindowClosing) return;
        // WebView owns the live byte streams. Keep it alive until the queue has drained.
        e.Cancel = true;
        WindowState = WindowState.Minimized;
    }

    private void Next(object? sender, RoutedEventArgs e) => Advance(files[index]);
    private void OpenExternal(object? sender, RoutedEventArgs e) => external?.Invoke(files[index].Source!);
    private void Dismiss(object? sender, RoutedEventArgs e) => Close();
}
