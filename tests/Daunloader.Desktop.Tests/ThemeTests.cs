using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    [AvaloniaTheory]
    [InlineData(BaseTheme.PastelPink, "Pastel Pink", "#FFF0F5")]
    [InlineData(BaseTheme.PowderBlue, "Powder Blue", "#EBF5FF")]
    [InlineData(BaseTheme.Lavender, "Lavender", "#F4EFFF")]
    [InlineData(BaseTheme.MintGreen, "Mint Green", "#EAF9F1")]
    [InlineData(BaseTheme.DeepBlue, "Deep Blue", "#12294A")]
    public void ColorThemeCoversPagesDialogsAndBackups(BaseTheme theme, string name, string background)
    {
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), paths: Paths);
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Settings);
        model.AccentIndex = (int)Accent.Amber;
        var picker = window.FindControl<ComboBox>("ThemePicker")!;
        picker.SelectedIndex = (int)theme;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(name, picker.SelectedItem);
        Assert.Equal("Theme default", window.FindControl<ComboBox>("AccentPicker")!.SelectedItem);
        Assert.Equal(Color.Parse(background), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
        CheckContrast(window, "AccentBrush", "SurfaceBrush");
        CheckContrast(window, "MutedBrush", "SurfaceBrush");
        CheckContrast(window, "MutedBrush", "InputBrush");
        CheckContrast(window, "TextBrush", "SideBrush");
        CheckContrast(window, "TextBrush", "SelectionBrush");
        CheckContrast(window, "TextBrush", "HoverBrush");
        Capture(window, $"{theme}-Settings");
        window.FindControl<ScrollViewer>("Body")!.ScrollToEnd();
        Capture(window, $"{theme}-About");
        Assert.True(window.FindControl<Button>("LogsButton")!.IsEffectivelyVisible);
        foreach (var page in new[] { Page.Dashboard, Page.Plugins, Page.Downloads })
        {
            model.Navigate(page);
            window.FindControl<ScrollViewer>("Body")!.ScrollToHome();
            Capture(window, $"{theme}-{page}");
        }

        Press(window, PhysicalKey.L, RawInputModifiers.Control);
        var dialog = Assert.IsType<AddLinksDialog>(Assert.Single(window.OwnedWindows));
        Assert.Same(window.Background, dialog.Background);
        Assert.Same(window.Resources["AccentBrush"], dialog.Resources["AccentBrush"]);
        SaveArchiveFrame(dialog, $"{theme}-Add");
        Press(dialog, PhysicalKey.Escape);
        var matching = Assert.IsAssignableFrom<ISolidColorBrush>(window.Resources["AccentBrush"]).Color;
        model.AccentIndex = (int)Accent.Custom;
        model.CustomColor = background;
        CheckContrast(window, "AccentBrush", "SurfaceBrush");
        model.AccentIndex = (int)Accent.ThemeDefault;
        Assert.Equal(matching, Assert.IsAssignableFrom<ISolidColorBrush>(window.Resources["AccentBrush"]).Color);
        Assert.Equal(model.Preferences, JsonPreferences.Import(JsonPreferences.Export(model.Preferences), new Preferences()));
        window.Close();
        using var restored = CreateModel();
        Assert.Equal((int)theme, restored.ThemeIndex);
        Assert.Equal((int)Accent.ThemeDefault, restored.AccentIndex);
        restored.ThemeIndex = (int)BaseTheme.Dark;
        Assert.Equal((int)Accent.Amber, restored.AccentIndex);
    }

    [AvaloniaFact]
    public void SwitchingBetweenColorAndNeutralThemesRestoresControlsAndManualAccent()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Settings);
        model.AccentIndex = (int)Accent.Rose;
        var picker = window.FindControl<ComboBox>("ThemePicker")!;
        picker.SelectedIndex = (int)BaseTheme.DeepBlue;
        model.AccentIndex = (int)Accent.Custom;
        picker.SelectedIndex = (int)BaseTheme.PastelPink;
        Assert.Equal((int)Accent.ThemeDefault, model.AccentIndex);
        Assert.Equal(Color.Parse("#FFF0F5"), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
        Assert.Contains("tinted", window.Classes);
        picker.SelectedIndex = (int)BaseTheme.Light;
        Assert.DoesNotContain("tinted", window.Classes);
        Assert.Equal((int)Accent.Rose, model.AccentIndex);
        Assert.Equal(Color.Parse("#FAFBFD"), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
        Assert.False(window.Resources.ContainsKey("ButtonBackground"));
        window.Close();
    }
}
