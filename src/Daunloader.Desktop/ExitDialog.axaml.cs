// Tells the main window whether to keep running or exit.
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Daunloader.Desktop;

public sealed partial class ExitDialog : Window
{
    public ExitDialog() => InitializeComponent();
    private void KeepOpen(object? sender, RoutedEventArgs e) => Close(false);
    private void StopAndExit(object? sender, RoutedEventArgs e) => Close(true);
}
