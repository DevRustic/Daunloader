// Sets the prompt text and buttons, then returns the user’s choice.
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Daunloader.Desktop;

public enum ReleaseChoice { Later, Suppress, Approve }

public sealed partial class ReleaseDialog : Window
{
    public ReleaseDialog() => InitializeComponent();

    public ReleaseDialog(string heading, string text) : this(heading, text, "", "", false)
    {
        Approve.IsVisible = false;
        Later.Content = "Close";
        Notes.LineHeight = 22;
    }

    public ReleaseDialog(string heading, string notes, string notice, string action, bool showSuppression) : this()
    {
        Title = "Daunloader";
        Heading.Text = heading;
        Notes.Text = notes;
        Notice.Text = notice;
        Notice.IsVisible = !string.IsNullOrWhiteSpace(notice);
        Approve.Content = action;
        Suppress.IsVisible = showSuppression;
        Opened += (_, _) => Later.Focus();
    }

    private void SuppressPrompts(object? sender, RoutedEventArgs e) => Close(ReleaseChoice.Suppress);
    private void Defer(object? sender, RoutedEventArgs e) => Close(ReleaseChoice.Later);
    private void ApproveRelease(object? sender, RoutedEventArgs e) => Close(ReleaseChoice.Approve);
}
