using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    [AvaloniaFact]
    public async Task LocalPluginTrustAndReloadRequireApprovalAndWorkByKeyboard()
    {
        var state = new SqliteStateStore(Paths);
        var model = new ShellViewModel(state, new JsonPreferences(Paths), paths: Paths);
        var window = new MainWindow(model) { Width = 830, Height = 600 };
        window.Show();
        model.Navigate(Page.Plugins);
        var mode = window.FindControl<Button>("DeveloperModeButton")!;
        var zip = window.FindControl<Button>("ImportLocalZip")!;
        var folder = window.FindControl<Button>("AddLocalFolder")!;
        var list = window.FindControl<ItemsControl>("LocalPlugins")!;
        Assert.False(model.DeveloperMode);
        Assert.False(zip.IsEffectivelyVisible || folder.IsEffectivelyVisible);
        Open(mode);
        Press(Prompt(), PhysicalKey.Escape);
        Assert.False(model.DeveloperMode);
        Open(mode);
        Approve(Prompt());
        Assert.True(model.DeveloperMode);
        Assert.True(zip.Focus() && folder.Focus());
        var build = Path.Combine(AppContext.BaseDirectory, "demo");
        var before = window.ReviewLocalPluginAsync(build, folder: true);
        var dialog = await WaitForPrompt();
        var notes = dialog.FindControl<TextBlock>("Notes")!.Text;
        Assert.Contains("Suggest downloads", notes);
        Assert.Contains("SHA-256", notes);
        Assert.Contains("org.daunloader.demo", notes);
        Press(dialog, PhysicalKey.Escape);
        await before;
        Assert.Empty(state.Plugins());
        var import = window.ReviewLocalPluginAsync(build, folder: true);
        Approve(await WaitForPrompt());
        await import;
        Assert.Empty(model.PluginRows);
        var row = Assert.Single(model.LocalRows);
        Assert.Null(row.Status);
        Assert.True(row.Plugin.Enabled && row.Plugin.IsManual);
        Assert.Equal(build, row.LocalPath);
        Assert.True(row.Configurable);
        Assert.Equal("Demo (local)", row.Name);
        Open(Action("v1.0.0"));
        Assert.Contains("offline example", Prompt().FindControl<TextBlock>("Notes")!.Text);
        Press(Prompt(), PhysicalKey.Escape);
        Open(Action("Configure"));
        var setup = Assert.IsType<ProviderDialog>(Assert.Single(window.OwnedWindows));
        var choices = Assert.Single(setup.GetVisualDescendants().OfType<ComboBox>());
        Assert.Equal("Windows", choices.SelectedItem);
        choices.SelectedItem = "Linux";
        Assert.True(setup.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Save").Focus());
        Press(setup, PhysicalKey.Enter);
        using (var handle = model.OpenSettings(row.Plugin))
        {
            Assert.NotNull(handle);
            Assert.Equal("Linux", model.StoreFor(row.Plugin).Load(handle.Provider)["platform"]);
            Assert.Equal("Windows", model.Store.Load(handle.Provider)["platform"]);
        }
        foreach (var theme in new[] { BaseTheme.Dark, BaseTheme.Light })
        {
            model.ThemeIndex = (int)theme;
            Capture(window, $"local-plugin-{theme}");
            Open(Action("Reload"));
            var reload = await WaitForPrompt();
            Assert.Contains("Same files", reload.FindControl<TextBlock>("Notes")!.Text);
            Press(reload, PhysicalKey.Escape);
        }
        Open(Action("Disable"));
        Assert.False(Assert.Single(model.LocalRows).Plugin.Enabled);
        Open(Action("Enable"));
        Assert.True(Assert.Single(model.LocalRows).Plugin.Enabled);
        Open(mode);
        Assert.False(model.DeveloperMode);
        Assert.False(Assert.Single(state.Plugins()).Enabled);
        Assert.False(folder.IsEffectivelyVisible);
        window.Close();

        Button Action(string label) => list.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content as string == label);
        void Open(Button button)
        {
            Assert.True(button.Focus());
            Press(window, PhysicalKey.Enter);
        }
        ReleaseDialog Prompt() => Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        async Task<ReleaseDialog> WaitForPrompt()
        {
            for (var i = 0; window.OwnedWindows.Count == 0 && i < 200; i++) await Task.Delay(20);
            return Prompt();
        }
        static void Approve(ReleaseDialog prompt)
        {
            Assert.True(prompt.FindControl<Button>("Approve")!.Focus());
            Press(prompt, PhysicalKey.Enter);
        }
    }
}
