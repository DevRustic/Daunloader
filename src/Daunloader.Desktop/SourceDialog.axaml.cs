// Keeps the menu open for browser links and returns other actions to the caller.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public sealed partial class SourceDialog : Window
{
    private readonly Action<Uri>? openPage;
    public SourceDialog() => InitializeComponent();

    public SourceDialog(SourceButton button, string? client, Action<Uri>? openPage = null) : this()
    {
        ArgumentNullException.ThrowIfNull(button);
        DataContext = button;
        this.openPage = openPage;
        TorrentNotice.IsVisible = button.Listings.SelectMany(r => r.Options).Any(o => o.Action == SourceAction.Magnet);
        TorrentNotice.Text = $"Torrent client · {client ?? "System default"}";
        Opened += (_, _) => Dismiss.Focus();
    }

    private void Choose(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SourceOption option }) return;
        if (option.Action == SourceAction.Page && openPage != null) openPage(option.Target);
        else Close(option);
    }

    private void DismissClick(object? sender, RoutedEventArgs e) => Close(null);
}
