using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    [AvaloniaFact]
    public async Task ReviewDependenciesTogetherAndRetainDisabledConsumers()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var feed = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var state = new SqliteStateStore(Paths);
        var consumers = feed.Catalog().Where(p => p.Access?.Requires.Length > 0).ToArray();
        foreach (var p in consumers) state.Save(new InstalledPlugin(p.Id, "0.9.0", false, false));
        var model = new ShellViewModel(state, new JsonPreferences(Paths), feed, Paths);
        var window = new MainWindow(model) { Width = 830, Height = 600 };
        window.Show();
        model.Navigate(Page.Plugins);
        Assert.Empty(model.Dependencies);
        Assert.Equal(feed.Catalog().Count(r => r.Access?.Service != true), model.ProviderCatalog.Count());
        ClickControl(window, window.FindControl<Button>("UpdateAll")!);
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        var text = prompt.FindControl<TextBlock>("Notes")!.Text;
        Assert.Contains("Shared dependency", text);
        Assert.Contains("Browser session", text);
        foreach (var item in consumers) Assert.Contains(item.Access!.Domains[0], text);
        Assert.Equal(2, state.Plugins().Count);
        ClickControl(prompt, prompt.FindControl<Button>("Approve")!);
        for (var i = 0; model.IsChecking && i < 200; i++) await Task.Delay(20);
        Assert.False(model.IsChecking);
        Assert.Equal("Updated 2 plugins. Installed 1 shared dependency.", model.PluginUpdateStatus);
        Assert.Equal(2, Assert.Single(model.Dependencies).Users.Length);
        Assert.All(model.PluginRows, row => Assert.False(row.Plugin.Enabled));
        var expander = window.FindControl<Expander>("SharedDependencies")!;
        Capture(window, "dependencies-closed");
        var header = Assert.Single(expander.GetVisualDescendants().OfType<ToggleButton>());
        header.Focus();
        Press(window, PhysicalKey.Space);
        Assert.True(expander.IsExpanded);
        Capture(window, "dependencies");
        var versions = window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.DataContext is PluginRow && b.Classes.Contains("version")).ToArray();
        Assert.Equal(3, versions.Length);
        Assert.Single(versions.Select(b => b.TranslatePoint(default, window)!.Value.X).Distinct());
        model.ThemeIndex = (int)BaseTheme.Light;
        Capture(window, "dependencies-light");
        window.Close();
    }
}
