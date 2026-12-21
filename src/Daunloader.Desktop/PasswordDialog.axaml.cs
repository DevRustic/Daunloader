// Returns the password for one extraction and clears the field on close.
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Daunloader.Desktop;

public sealed partial class PasswordDialog : Window
{
    public PasswordDialog()
    {
        InitializeComponent();
        Opened += (_, _) => Secret.Focus();
        Closed += (_, _) => Secret.Clear();
    }

    public PasswordDialog(string file, bool retry) : this()
    {
        FileLabel.Text = file;
        Issue.IsVisible = retry;
    }

    private void CheckInput(object? sender, TextChangedEventArgs e) => Unlock.IsEnabled = !string.IsNullOrEmpty(Secret.Text);
    private void Skip(object? sender, RoutedEventArgs e) => Close();
    private void Submit(object? sender, RoutedEventArgs e) => Close(Secret.Text);
}
