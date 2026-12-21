// Checks each link and optional checksum before returning the batch.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed record DownloadBatch(string Name, IReadOnlyList<DownloadItem> Items);

public sealed partial class AddLinksDialog : Window
{
    public AddLinksDialog() => InitializeComponent();

    public AddLinksDialog(string destination) : this()
    {
        Location.Text = "Save to " + destination;
        Opened += (_, _) => Links.Focus();
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private void Submit(object? sender, RoutedEventArgs e)
    {
        var lines = (Links.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Issue.IsVisible = true;
        if (lines.Length is 0 or > 100)
        {
            Issue.Text = "Enter between 1 and 100 links.";
            return;
        }

        List<DownloadItem> items = [];
        foreach (var line in lines)
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 2 || !Uri.TryCreate(parts[0], UriKind.Absolute, out var source)
                || !DownloadScheduler.IsDirectLink(source)
                || parts.Length == 2 && (parts[1].Length != 64 || !parts[1].All(Uri.IsHexDigit)))
            {
                Issue.Text = $"Check the link and optional checksum on line {items.Count + 1}.";
                return;
            }

            items.Add(new DownloadItem(source, parts.Length > 1 ? parts[1] : null));
        }

        var name = TitleBox.Text?.Trim();
        Close(new DownloadBatch(string.IsNullOrEmpty(name) ? items[0].Source.IdnHost : name, items));
    }
}
