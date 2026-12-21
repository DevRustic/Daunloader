// Loads the current accent and returns the chosen color as hex.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Daunloader.Desktop;

public sealed partial class ColorDialog : Window
{
    public ColorDialog() => InitializeComponent();

    public ColorDialog(string hex) : this()
    {
        Picker.Color = Color.TryParse(hex, out var color) ? color : Colors.Teal;
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
    private void Save(object? sender, RoutedEventArgs e) => Close($"#{Picker.Color.R:X2}{Picker.Color.G:X2}{Picker.Color.B:X2}");
}
