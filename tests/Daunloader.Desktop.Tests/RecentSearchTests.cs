using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    private static void ClickControl(Window window, Control control)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.True(control.IsEffectivelyVisible);
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point, RawInputModifiers.None);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task ClipboardAutofillRunsOnlyOnceUntilFocusLeavesSearch()
    {
        var model = CreateModel();
        model.MonitorClipboard = true;
        var window = new MainWindow(model);
        window.Show();
        var search = window.FindControl<TextBox>("Search")!;
        var clear = window.FindControl<Button>("ClearSearch")!;
        var clipboard = window.Clipboard!;
        const string first = "https://example.invalid/first.zip";
        const string second = "https://example.invalid/second.zip";
        await clipboard.SetTextAsync(first);
        ClickControl(window, search);
        Assert.Equal(first, model.Query);
        ClickControl(window, clear);
        ClickControl(window, search);
        Assert.Equal("", model.Query);
        await clipboard.SetTextAsync(second);
        Press(window, PhysicalKey.K, RawInputModifiers.Control);
        Assert.Equal("", model.Query);

        model.Navigate(Page.Downloads);
        window.FindControl<Button>("AddLinks")!.Focus();
        Dispatcher.UIThread.RunJobs();
        Press(window, PhysicalKey.K, RawInputModifiers.Control);
        Assert.Equal(second, model.Query);
        search.SelectAll();
        Press(window, PhysicalKey.Backspace);
        ClickControl(window, search);
        Assert.Equal("", model.Query);
        Assert.Empty(model.Jobs);
        Assert.Empty(window.OwnedWindows);
        window.Close();
    }

    [AvaloniaFact]
    public async Task ClearButtonDoesNotImportTheClipboardAndRecentSearchesCanBeReusedAndDeleted()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        Assert.NotNull(window.Icon);
        var search = window.FindControl<TextBox>("Search")!;
        var clear = window.FindControl<Button>("ClearSearch")!;
        var panel = window.FindControl<Border>("SearchPanel")!;
        Assert.False(clear.IsEffectivelyVisible);
        Press(window, PhysicalKey.K, RawInputModifiers.Control);
        Assert.False(panel.IsEffectivelyVisible);
        foreach (var title in new[] { "Moss & Motor", "Ember Ridge", "Orbit" })
        {
            search.Text = title;
            Press(window, PhysicalKey.Enter);
        }
        Capture(window, "search-clear");
        await window.Clipboard!.SetTextAsync("https://example.invalid/files/test.zip");
        model.MonitorClipboard = true;
        ClickControl(window, clear);
        Assert.True(search.IsFocused);
        Assert.True(string.IsNullOrEmpty(search.Text));
        Assert.False(clear.IsEffectivelyVisible);
        Assert.True(panel.IsEffectivelyVisible);
        Assert.Equal(["Orbit", "Ember Ridge", "Moss & Motor"], model.Suggestions.Select(c => c.Title));
        Capture(window, "recent-dark");
        model.ThemeIndex = (int)BaseTheme.Light;
        window.Width = 830;
        window.Height = 510;
        Capture(window, "recent-light");
        Press(window, PhysicalKey.ArrowDown);
        Assert.True(panel.IsKeyboardFocusWithin);
        Press(window, PhysicalKey.ArrowDown);
        Assert.Equal("Ember Ridge", Assert.IsType<SearchChoice>(Assert.Single(
            panel.GetVisualDescendants().OfType<Button>(), b => b.IsFocused).DataContext).Title);
        Press(window, PhysicalKey.Enter);
        Assert.Equal("Ember Ridge", model.Query);
        Assert.Equal("Ember Ridge", Assert.Single(model.Results).Game.Title);
        Assert.False(panel.IsEffectivelyVisible);
        model.MonitorClipboard = false;
        ClickControl(window, clear);
        var remove = panel.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("clear"));
        ClickControl(window, remove);
        Assert.Equal(["Orbit", "Moss & Motor"], model.Suggestions.Select(s => s.Title));
        Press(window, PhysicalKey.Escape);
        Assert.False(panel.IsEffectivelyVisible);
        ClickControl(window, search);
        Assert.True(panel.IsEffectivelyVisible);
        ClickControl(window, panel.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("choice")));
        Assert.Equal("Orbit", model.Query);
        Assert.Equal(2, model.Results.Count);
        ClickControl(window, clear);
        Assert.True(model.ShowingRecentSearches);
        Capture(window, "before-clear-recents");
        ClickControl(window, window.FindControl<Button>("ClearRecents")!);
        Capture(window, "after-clear-recents");
        Assert.Empty(new SqliteStateStore(Paths).RecentSearches());
        Assert.True(search.IsFocused);
        Assert.Empty(model.Suggestions);
        Assert.False(panel.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void RecentSearchesFitSmallWindowsAndDismissOnFocusChange()
    {
        var state = new SqliteStateStore(Paths);
        foreach (var title in new[] { "Earlier", "Sunroof Sundays", "Pale Orbit", "Pond Crown", "Moss & Motor", "Ember Ridge", "Orbit Breaker" })
            state.RememberSearch(title);
        var model = CreateModel();
        var window = new MainWindow(model) { Width = 830, Height = 510 };
        window.Show();
        model.Navigate(Page.Downloads);
        Press(window, PhysicalKey.K, RawInputModifiers.Control);
        Capture(window, "recent-six");
        var panel = window.FindControl<Border>("SearchPanel")!;
        var last = panel.GetVisualDescendants().OfType<Button>().Last(b => b.Classes.Contains("choice"));
        Assert.True(last.TranslatePoint(new Point(0, last.Bounds.Height), panel)!.Value.Y <= panel.Bounds.Height);
        ClickControl(window, window.FindControl<Button>("OlderSearches")!);
        Assert.Equal("Earlier", Assert.Single(model.Suggestions).Title);
        ClickControl(window, window.FindControl<Button>("NewerSearches")!);
        Assert.Equal(6, model.Suggestions.Count);
        Press(window, PhysicalKey.Escape);
        Assert.False(panel.IsEffectivelyVisible);
        Press(window, PhysicalKey.ArrowDown);
        Assert.True(panel.IsKeyboardFocusWithin);
        Press(window, PhysicalKey.ArrowUp);
        Assert.True(window.FindControl<TextBox>("Search")!.IsFocused);
        window.FindControl<Button>("AddLinks")!.Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.False(panel.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task OnlyCompletedGameSearchesPersistAcrossRestarts()
    {
        using (var model = CreateModel())
        {
            foreach (var query in new[] { "https://example.invalid/private", "magnet:?xt=test", @"C:\files\test.torrent", "not a real title" })
            {
                model.Query = query;
                await model.SubmitAsync();
            }
            model.Query = "Ember";
            Assert.Empty(new SqliteStateStore(Paths).RecentSearches());
            foreach (var query in new[] { "Moss", "Orbit", "Ember", "Pond", "Sunroof", "Game 3", "igdb:4000000001", "  ORBIT  " })
            {
                model.Query = query;
                await model.SubmitAsync();
            }
        }
        using var restored = CreateModel();
        restored.ShowRecentSearches();
        Assert.Equal(["ORBIT", "igdb:4000000001", "Game 3", "Sunroof", "Pond", "Ember"], restored.Suggestions.Select(s => s.Title));
        restored.PageSearches(true);
        Assert.Equal("Moss", Assert.Single(restored.Suggestions).Title);
        restored.PageSearches(false);
        await restored.ChooseSearchAsync(restored.Suggestions[1]);
        Assert.Equal("Ember Ridge", restored.SelectedGame?.Game.Title);
        restored.Navigate(Page.Settings);
        restored.Query = "";
        Assert.False(restored.HasSuggestions);
        Assert.DoesNotContain("ORBIT", JsonPreferences.Export(restored.Preferences));
    }

    [AvaloniaFact]
    public async Task ClearingTheFieldCancelsOutstandingRequestsAndChoosingAutocompleteRecordsTheFullTitle()
    {
        var provider = new SlowProvider();
        using var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), provider: provider);
        model.Query = "orbit";
        await model.SubmitAsync();
        model.Query = "orb";
        await model.ChooseSearchAsync(model.Suggestions[0]);
        Assert.Equal("Orbit Breaker", model.SelectedGame?.Game.Title);
        model.Query = "old";
        var pending = model.SubmitAsync();
        model.Query = "";
        provider.Pending.SetResult([]);
        await pending;
        Assert.True(model.ShowingRecentSearches);
        Assert.Equal(["Orbit Breaker", "orbit"], model.Suggestions.Select(s => s.Title));
        model.Navigate(Page.Downloads);
        Assert.False(model.HasSuggestions);
    }
}
