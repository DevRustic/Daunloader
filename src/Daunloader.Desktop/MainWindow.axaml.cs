// Coordinates navigation, search input, theme changes and closing the window.
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The Avalonia Closed event disposes the Windows shell on the UI thread.")]
public sealed partial class MainWindow : Window
{
    private readonly ShellViewModel model;
    private readonly Action? requestUninstall;
    private readonly ITorrentLauncher torrents;
    private bool prompting;
    private bool exiting;

    public MainWindow() : this(App.CreateModel()) { }

    public MainWindow(ShellViewModel model, Action? requestUninstall = null, ITorrentLauncher? torrents = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        this.model = model;
        InitializeComponent();
        this.requestUninstall = requestUninstall;
        this.torrents = torrents ?? new TorrentLauncher();
        UninstallButton.IsVisible = requestUninstall != null;
        SizeChanged += (_, e) =>
        {
            Classes.Set("compact", e.NewSize.Height < 600);
            model.SetColumns(e.NewSize.Width switch { < 950 => 4, < 1300 => 5, < 1550 => 6, _ => 8 });
        };
        ApplyAppearance();
        DataContext = model;
        ApplyDashboardOrder();
        model.PropertyChanged += OnModelChanged;
        Search.AddHandler(PointerPressedEvent, ShowRecentOnClick, RoutingStrategies.Tunnel, handledEventsToo: true);
        Search.AddHandler(KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
        SearchPanel.AddHandler(KeyDownEvent, OnSuggestionKey, RoutingStrategies.Tunnel);
        Search.GotFocus += OnSearchFocus;
        Search.LostFocus += CheckSearchFocus;
        SearchPanel.LostFocus += CheckSearchFocus;
        Body.AddHandler(PointerPressedEvent, (_, _) => model.DismissSuggestions(), RoutingStrategies.Tunnel, handledEventsToo: true);
        Opened += AttachShell;
        Opened += OnStartupCheck;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) =>
        {
            model.TickQueue();
            model.RefreshJobs();
            if (!managingFiles && !model.IsChecking && !prompting && model.NextArchive() is { } archive)
            {
                _ = ManageAsync(archive, FileAction.AutoExtract);
            }

            CheckVisibleDownloads();
            UpdateShell();
            model.SampleSpeed(Environment.TickCount64 / 1000, model.BytesPerSecond);
            model.RefreshDay(DateOnly.FromDateTime(DateTime.Today));
        };
        timer.Start();
        Closed += (_, _) =>
        {
            timer.Stop();
            if (OperatingSystem.IsWindows())
            {
                shell?.Dispose();
                shell = null;
            }
            FinishSlide();
            EndReorder();
            model.PropertyChanged -= OnModelChanged;
            model.Dispose();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(model.Query)) searchRevision++;

        if (e.PropertyName == nameof(model.DashboardRows))
        {
            ApplyDashboardOrder();
        }

        if (e.PropertyName == nameof(model.Preferences))
        {
            ApplyAppearance();
            foreach (var window in siteWindows.Values) ApplyDialogTheme(window);
        }
    }

    private Dictionary<string, IBrush> paletteBrushes = [];
    private (BaseTheme Theme, Accent Accent, string Custom)? appearance;

    private void ApplyAppearance()
    {
        var theme = model.Preferences.Theme;
        var selected = model.SelectedAccent;
        var next = (theme, selected, model.CustomColor);
        if (appearance == next)
        {
            return;
        }

        appearance = next;
        var palette = ThemePalette.For(theme);
        Classes.Set("tinted", palette != null);
        var dark = palette?.Dark ?? theme is not (BaseTheme.Light or BaseTheme.Ivory);
        foreach (var key in paletteBrushes.Keys)
        {
            Resources.Remove(key);
        }

        paletteBrushes.Clear();
        RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        ApplyPalette();
        var resources = Application.Current!.Resources;
        var accent = selected == Accent.ThemeDefault ? Accent.Teal : selected;
        var prefix = $"{(dark ? BaseTheme.Dark : BaseTheme.Light)}{accent}";
        if (palette == null && !model.CustomAccent)
        {
            Resources["AccentBrush"] = resources[prefix];
            Resources["SelectionBrush"] = resources[prefix + "Selection"];
            return;
        }

        var surface = palette != null ? Color.Parse(palette.Surface)
            : ((ISolidColorBrush)this.FindResource(RequestedThemeVariant, "SurfaceBrush")!).Color;
        Color color;
        if (model.CustomAccent)
        {
            color = Color.Parse(model.CustomColor);
        }
        else
        {
            color = selected == Accent.ThemeDefault ? Color.Parse(palette!.Accent)
                : ((ISolidColorBrush)resources[prefix]!).Color;
        }

        while (Contrast(surface, color) < 4.5)
        {
            color = Blend(color, dark ? Colors.White : Colors.Black, 0.08);
        }

        var highlight = new SolidColorBrush(color);
        var selection = new SolidColorBrush(Blend(surface, color, 0.18));
        paletteBrushes = palette?.Brushes(highlight, selection) ?? new()
        {
            ["AccentBrush"] = highlight,
            ["SelectionBrush"] = selection
        };
        foreach (var (key, brush) in paletteBrushes)
        {
            Resources[key] = brush;
        }
    }

    private Task<T> ShowThemedAsync<T>(Window dialog)
    {
        ApplyDialogTheme(dialog);
        return dialog.ShowDialog<T>(this);
    }

    private void ApplyDialogTheme(Window dialog)
    {
        dialog.RequestedThemeVariant = RequestedThemeVariant;
        dialog.Classes.Set("tinted", Classes.Contains("tinted"));
        foreach (var (key, brush) in paletteBrushes)
        {
            dialog.Resources[key] = brush;
        }

        foreach (var key in new[] { "SurfaceBrush", "SideBrush", "InputBrush", "HoverBrush", "TrackBrush", "AccentBrush", "SelectionBrush" })
            dialog.Resources[key] = this.FindResource(RequestedThemeVariant, key);
    }

    private void ApplyPalette()
    {
        var palette = model.Preferences.Theme switch
        {
            BaseTheme.Midnight => ("#111827", "#080F1B", "#18243B", "#22324A", "#30425D"),
            BaseTheme.Graphite => ("#202122", "#151617", "#292B2C", "#333536", "#47494A"),
            BaseTheme.Ivory => ("#FFFCF5", "#F1EBDE", "#FFFEFA", "#EFE7D8", "#E6DECF"),
            _ => default
        };
        void Set(string key, string? value)
        {
            if (value == null)
            {
                Resources.Remove(key);
            }
            else
            {
                Resources[key] = new SolidColorBrush(Color.Parse(value));
            }
        }

        Set("SurfaceBrush", palette.Item1);
        Set("SideBrush", palette.Item2);
        Set("InputBrush", palette.Item3);
        Set("HoverBrush", palette.Item4);
        Set("TrackBrush", palette.Item5);
    }

    private static Color Blend(Color a, Color b, double fraction)
    {
        byte Mix(byte x, byte y) => (byte)Math.Round(x + (y - x) * fraction);
        return Color.FromRgb(Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
    }

    private static double Contrast(Color a, Color b)
    {
        static double Linear(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        static double Luminance(Color c) => 0.2126 * Linear(c.R / 255d) + 0.7152 * Linear(c.G / 255d) + 0.0722 * Linear(c.B / 255d);
        var x = Luminance(a);
        var y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private void Navigate(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<Page>(tag, out var page))
        {
            model.Navigate(page);
            Body.ScrollToHome();
        }
    }

    private void FilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: string label })
        {
            model.Filter(Enum.TryParse<JobState>(label, out var state) ? state : null, label == "Issues");
        }
    }

    private void CheckSearchFocus(object? sender, RoutedEventArgs e)
    {
        // Focus can move between the input and a row in the same key or pointer event.
        Dispatcher.UIThread.Post(() =>
        {
            if (!Search.IsKeyboardFocusWithin && !SearchPanel.IsKeyboardFocusWithin)
            {
                inSearch = false;
                searchRevision++;
                model.DismissSuggestions();
            }
        });
    }

    private void ClearSearchClick(object? sender, RoutedEventArgs e)
    {
        inSearch = true;
        model.Query = string.Empty;
        Search.Focus();
    }

    private void PageSearches(object? sender, RoutedEventArgs e)
    {
        Search.Focus();
        model.PageSearches(sender == OlderSearches);
    }

    private void ClearRecentsClick(object? sender, RoutedEventArgs e)
    {
        Search.Focus();
        model.ForgetSearch(null);
    }

    private void ForgetRecent(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SearchChoice choice }) return;
        Search.Focus();
        model.ForgetSearch(choice.Title);
    }

    private async void ChooseSearch(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SearchChoice choice }) return;
        RememberRoot();
        Search.Focus();
        var search = model.ChooseSearchAsync(choice);
        Search.CaretIndex = Search.Text?.Length ?? 0;
        await search;
        if (model.Query == choice.Title && model.Browsing && model.Feedback == null) Body.ScrollToHome();
    }

    private IEnumerable<Button> ChoiceButtons() =>
        TitleSuggestions.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("choice"));

    private void OnSuggestionKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Up or Key.Escape)) return;
        var buttons = ChoiceButtons().ToArray();
        var index = Array.FindIndex(buttons, b => b.IsFocused);
        if (e.Key == Key.Escape || e.Key == Key.Up && index <= 0)
        {
            Search.Focus();
            if (e.Key == Key.Escape) model.DismissSuggestions();
        }
        else if (buttons.Length > 0) buttons[Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, buttons.Length - 1)].Focus();
        e.Handled = true;
    }

    private async void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (!Search.IsFocused) return;
        if (e.Key == Key.Escape && model.HasSuggestions)
        {
            model.DismissSuggestions();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && !model.HasQuery && !model.HasSuggestions)
        {
            model.ShowRecentSearches();
            if (!model.HasSuggestions) return;
            Dispatcher.UIThread.Post(() => ChoiceButtons().FirstOrDefault()?.Focus(), DispatcherPriority.Loaded);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && model.HasSuggestions)
        {
            ChoiceButtons().FirstOrDefault()?.Focus();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (TorrentTarget.Recognizes(model.Query))
        {
            await OfferTorrentAsync(model.Query!, fromSearch: true);
            return;
        }

        if (model.ImportLink() is not { } source)
        {
            RememberRoot();
            await model.SubmitAsync();
            if (model.Browsing && model.Feedback == null && !string.IsNullOrWhiteSpace(model.Query))
            {
                Body.ScrollToHome();
            }

            return;
        }

        await OfferLinkAsync(source, true);
    }

    private async Task OfferLinkAsync(Uri source, bool submitted, string? pluginId = null)
    {
        var name = DownloadScheduler.SuggestedName(source);
        var destination = model.Destination(source, pluginId);
        var duplicate = DownloadFiles.HasDuplicates([new(source)], model.Jobs, destination);
        var dialog = new ReleaseDialog(duplicate ? "Possible duplicate. Download another copy?" : "Add download?", $"{name}\nFrom {source.IdnHost}\nSave to {destination}",
            "The link is saved locally so you can resume the download.", "Download", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) == ReleaseChoice.Approve && model.AddDownload(source, pluginId))
        {
            if (submitted)
            {
                model.Query = null;
            }

            Filters.SelectedIndex = 0;
            model.ResetHistory();
            model.Navigate(Page.Downloads);
            Body.ScrollToHome();
        }
    }

    private async void ChooseColor(object? sender, RoutedEventArgs e)
    {
        var dialog = new ColorDialog(model.CustomColor);
        if (await ShowThemedAsync<string?>(dialog) is { } color)
        {
            model.CustomColor = color;
        }
    }

    private async void ChooseFolder(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a download folder"
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } directory)
        {
            model.SelectFolder(directory);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (model.ShowQueue && e.Key == Key.F5)
        {
            _ = RefreshVisibleAsync();
            e.Handled = true;
        }
        else if (e.KeyModifiers == KeyModifiers.Control && Shortcut(e.Key))
        {
            e.Handled = true;
        }
        else if (model.HasSuggestions && e.Key == Key.Escape)
        {
            model.DismissSuggestions();
            e.Handled = true;
        }
        else if (model.Browsing && e.Key == Key.Escape)
        {
            ReturnFromDiscovery();
            e.Handled = true;
        }
        else if (model.SearchVisible && e.Key == Key.K && e.KeyModifiers == KeyModifiers.Control)
        {
            Search.Focus();
            Search.SelectAll();
            model.ShowRecentSearches();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || exiting)
        {
            return;
        }

        if (OperatingSystem.IsWindows() && model.CloseToTray && !e.IsProgrammatic &&
            e.CloseReason == WindowCloseReason.WindowClosing && !exiting && !prompting && !model.IsChecking && shell?.SetTray(true) == true)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (model.IsChecking || managingFiles)
        {
            e.Cancel = true;
            return;
        }

        if (prompting || !model.RequestExit(confirmed: false))
        {
            e.Cancel = true;
            if (!prompting)
            {
                _ = ConfirmExitAsync();
            }
        }
    }

    private void CloseAfterConfirmation(Action? afterClose = null)
    {
        if (exiting || !IsVisible)
        {
            return;
        }

        exiting = model.RequestExit(confirmed: true);
        if (afterClose != null)
        {
            Closed += (_, _) => afterClose();
        }

        Close();
    }

    private async Task ConfirmExitAsync()
    {
        prompting = true;
        try
        {
            var dialog = new ExitDialog();
            if (await ShowThemedAsync<bool>(dialog))
            {
                await Dispatcher.UIThread.InvokeAsync(() => CloseAfterConfirmation(), DispatcherPriority.Background);
            }
        }
        catch (SqliteException)
        {
            var error = new Window
            {
                Title = "Daunloader",
                Width = 420,
                Height = 110,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextBlock { Margin = new Thickness(20), Text = "Unable to save progress. Try closing again." }
            };
            await ShowThemedAsync<object?>(error);
        }
        finally
        {
            prompting = false;
        }
    }
}
