// Checks the mirror’s links and builds a batch from the selected files.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public sealed partial class SourceFilesDialog : Window
{
    private readonly HashSet<string> selected = [];
    private IReadOnlyList<SourceFile> files = [];

    public SourceFilesDialog() => InitializeComponent();

    public SourceFilesDialog(IPackageSource provider, SourceOption mirror, string title, Func<SourceFile, string> destination,
        Action<Uri>? openList = null, IReadOnlyList<SourceFile>? supplied = null) : this()
    {
        ArgumentNullException.ThrowIfNull(mirror);
        TitleText.Text = title;
        var lifetime = new CancellationTokenSource();
        var reader = provider.Capability<IFileListReader>();
        var host = mirror.FileHost;
        var supportsImport = supplied == null && reader != null && host != null;
        HostHint.Text = $"Paste links for {host}.";
        OpenList.IsVisible = openList != null;
        OpenList.Click += (_, _) => openList?.Invoke(mirror.Target);
        Links.TextChanged += (_, _) => Review.IsEnabled = !string.IsNullOrWhiteSpace(Links.Text);
        Review.Click += async (_, _) => await ReadAsync(Links.Text ?? "");
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            Links.Text = null;
        };
        Opened += async (_, _) =>
        {
            Dismiss.Focus();
            await ReadAsync(null);
        };

        async Task ReadAsync(string? text)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            Summary.Text = $"Reading {mirror.Label}…";
            Loading.IsVisible = true;
            Issue.IsVisible = false;
            Review.IsEnabled = ImportPanel.IsEnabled = false;
            try
            {
                files = supplied ?? await (supportsImport
                    ? reader!.ReadFileListAsync(new(mirror.Target, host!, text == null ? null : SelectedLinks(text, host!)), token)
                    : provider.FilesAsync(mirror.Target, token)).WaitAsync(token);
                if (!IsVisible) return;
                if (files.Count == 0) throw new FileListException(FileListIssue.NoMatchingLinks);
                if (files.Count > 1000) throw new FileListException(FileListIssue.TooLarge);
                if (files.Any(f => !Valid(f) || supportsImport && f.Page.IdnHost != host) ||
                    files.DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Count() != files.Count)
                    throw new FileListException(FileListIssue.InvalidFile);
                var hosts = files.Select(f => f.Page.IdnHost).Distinct().ToArray();
                var site = hosts.Length == 1 ? hosts[0] : $"{hosts.Length} hosts";
                Summary.Text = $"{mirror.Label} · {site}";
                ImportPanel.IsVisible = Review.IsVisible = false;
                Links.Text = null;
                Start.IsVisible = FileScroll.IsVisible = Location.IsVisible = true;
                Populate(destination);
                if (text != null) Start.Focus();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!IsVisible) return;
                Summary.Text = mirror.Label;
                Issue.Text = Reason(ex);
                Issue.IsVisible = true;
                Start.IsEnabled = false;
                Start.IsVisible = !supportsImport;
                ImportPanel.IsVisible = Review.IsVisible = supportsImport;
                ImportPanel.IsEnabled = true;
                Review.IsEnabled = !string.IsNullOrWhiteSpace(Links.Text);
                if (supportsImport) Links.Focus();
                else Dismiss.Content = "Close";
            }
            finally { Loading.IsVisible = false; }
        }
    }

    private static string SelectedLinks(string text, string host)
    {
        if (text.Length > 2 << 20) throw new FileListException(FileListIssue.TooLarge);
        var urls = new List<string>();
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var start = word.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            var value = word[start..].TrimEnd(')', ']', '>', ',', ';');
            if (Uri.TryCreate(value, UriKind.Absolute, out var url) &&
                url is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } && url.IdnHost == host)
                urls.Add(url.AbsoluteUri);
        }
        return urls.Count == 0 ? throw new FileListException(FileListIssue.NoMatchingLinks) : string.Join('\n', urls);
    }

    private static string Reason(Exception error) => error switch
    {
        PluginFailureException failure => failure.Message,
        OperationCanceledException => "The file list took too long to load.",
        FileListException { Issue: FileListIssue.MissingPart } => "The archive has a gap in its part numbers. Check the list for missing parts.",
        FileListException { Issue: FileListIssue.NeedsBrowser } => "Open the file list in your browser to continue.",
        FileListException { Issue: FileListIssue.Unreadable } => "Daunloader couldn’t read this shared list automatically.",
        FileListException { Issue: FileListIssue.Unavailable } => "The site says this file list is unavailable.",
        FileListException { Issue: FileListIssue.NoMatchingLinks } => "No file links matched the selected mirror.",
        FileListException { Issue: FileListIssue.TooLarge } => "The file list is too large to review.",
        FileListException { Issue: FileListIssue.InvalidFile } => "The list contains an invalid link or filename.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "The site asked Daunloader to wait. Try again later.",
        HttpRequestException { StatusCode: { } code } => $"The file list request returned HTTP {(int)code}.",
        _ => "Daunloader couldn’t load the file list. Try again later."
    };

    private static bool Valid(SourceFile file) =>
        file is { Name.Length: > 0 } && DownloadScheduler.ValidFileName(file.Name) &&
        file.Page is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Host.Length: > 0 } &&
        (file.OptionalGroup == null || file.OptionalGroup.Length is > 0 and <= 160 && !file.OptionalGroup.Any(char.IsControl)) &&
        (file.Sha256 == null || file.Sha256.Length == 64 && file.Sha256.All(Uri.IsHexDigit));

    private void Populate(Func<SourceFile, string> destination)
    {
        var required = files.Where(f => f.OptionalGroup == null).ToList();
        if (required.Count == 1)
        {
            Choices.Children.Add(new TextBlock { Text = required[0].Name, TextWrapping = TextWrapping.Wrap });
            if (required[0].Sha256 is { } hash)
                Choices.Children.Add(new SelectableTextBlock { Text = $"SHA-256\n{hash}", FontSize = 12, TextWrapping = TextWrapping.Wrap });
        }
        else if (required.Count > 1)
        {
            Choices.Children.Add(new Expander
            {
                Header = $"{required.Count} required files",
                Content = new TextBlock { Text = string.Join("\n", required.Select(f => f.Name)), TextWrapping = TextWrapping.Wrap }
            });
        }
        if (required.Count < files.Count) Choices.Children.Add(new TextBlock { Text = "Optional files", Classes = { "section" } });
        foreach (var group in files.Where(f => f.OptionalGroup != null).GroupBy(f => f.OptionalGroup!))
        {
            var check = new CheckBox { Content = group.Count() == 1 ? group.First().Name : $"{group.Key} ({group.Count()} parts)" };
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) selected.Add(group.Key);
                else selected.Remove(group.Key);
                Refresh(destination);
            };
            Choices.Children.Add(check);
        }
        Refresh(destination);
    }

    private IEnumerable<SourceFile> Chosen() => files.Where(f => f.OptionalGroup == null || selected.Contains(f.OptionalGroup));

    private void Refresh(Func<SourceFile, string> destination)
    {
        var count = Chosen().Count();
        Start.IsEnabled = count > 0;
        Start.Content = count == 1 ? "Download 1 file" : $"Download {count} files";
        Location.Text = count == 0 ? "" : "Save to " + destination(Chosen().First());
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
    private void Submit(object? sender, RoutedEventArgs e) =>
        Close(new DownloadBatch(TitleText.Text!, Chosen().Select(f => new DownloadItem(f.Page, f.Sha256, f.Name)).ToArray()));
}
