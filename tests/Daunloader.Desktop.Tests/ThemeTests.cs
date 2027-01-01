using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    [AvaloniaFact]
    public void EveryThemeStylesCodeOnlyWindowsAndPluginCredentials()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        foreach (var theme in Enum.GetValues<BaseTheme>())
        {
            model.ThemeIndex = (int)theme;
            foreach (var page in Enum.GetValues<Page>())
            {
                model.Navigate(page);
                window.UpdateLayout();
                CheckPanels(window);
            }
            var fixture = new Configuration { Settings = [new("key", "Steam Web API key", SettingKind.Secret, Maximum: 32)] };
            var dialog = new ProviderDialog(fixture, "Steam", new ProviderSettings(Paths));
            window.ApplyDialogTheme(dialog);
            dialog.Show(window);
            var secret = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), box => box.PasswordChar != default);
            secret.Focus();
            dialog.KeyTextInput("offline-fixture");
            Dispatcher.UIThread.RunJobs();
            Assert.True(secret.IsFocused);
            Assert.Same(window.Background, dialog.Background);
            Assert.Same(window.Resources["TextBrush"], dialog.Foreground);
            var border = secret.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
            Assert.Same(window.Resources["InputBrush"], border.Background);
            CheckPanels(dialog);
            foreach (var key in new[] { "ButtonBackground", "TextControlBackgroundFocused", "ComboBoxDropDownBackground",
                "ComboBoxItemBackgroundPointerOver", "MenuFlyoutPresenterBackground", "ToolTipBackground", "ExpanderHeaderBackgroundPointerOver" })
                Assert.Same(window.Resources[key], dialog.Resources[key]);
            SaveArchiveFrame(dialog, "plugin-settings-" + theme);
            Press(dialog, PhysicalKey.Escape);
            Assert.False(dialog.IsVisible);
        }
        window.Close();

        static void CheckPanels(Window root)
        {
            foreach (var control in root.GetVisualDescendants().OfType<Control>())
            {
                if (!control.IsEffectivelyVisible || control.Bounds is not { Width: >= 30, Height: >= 16 }) continue;
                var background = control switch
                {
                    Border b => b.Background,
                    ContentPresenter c => c.Background,
                    TemplatedControl t => t.Background,
                    Panel p => p.Background,
                    _ => null
                };
                Assert.False(background is ISolidColorBrush { Color: { A: 255, R: < 12, G: < 12, B: < 12 } },
                    $"Black panel in {root.Title}: {control.GetType().Name} {control.Name}");
            }
        }
    }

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
        Assert.Same(window.Resources["InputBrush"], window.Resources["ButtonBackground"]);
        picker.SelectedIndex = (int)BaseTheme.Light;
        Assert.Equal((int)Accent.Rose, model.AccentIndex);
        Assert.Equal(Color.Parse("#FAFBFD"), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
        Assert.Equal(Color.Parse("#FFFFFF"), Assert.IsAssignableFrom<ISolidColorBrush>(window.Resources["ButtonBackground"]).Color);
        window.Close();
    }
}
