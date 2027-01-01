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
    private sealed class Configuration : IProviderPlugin
    {
        public string Id { get; } = "test.daunloader." + Guid.NewGuid().ToString("N");
        public IReadOnlyList<PluginSetting> Settings { get; init; } = [
            new("text", "Name", SettingKind.Text, "Test"),
            new("password", "API key", SettingKind.Secret),
            new("count", "Count", SettingKind.Number, "4", Minimum:1, Maximum:10),
            new("toggle", "Enabled", SettingKind.Toggle, "true"),
            new("choice", "Country", SettingKind.Choice, "CA", Choices:["US","CA"]),
            new("folder", "Download folder", SettingKind.Directory, Required:false)
        ];
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [AvaloniaFact]
    public void CredentialIsMaskedAndExcludedFromPluginJsonAndCanBeForgotten()
    {
        var store = new ProviderSettings(Paths);
        var plugin = new Configuration();
        // Leave any shared Linux keyring untouched in CI.
        if (!OperatingSystem.IsWindows() && store.CanPersist(plugin.Id)) return;
        var values = store.Load(plugin);
        values["password"] = Guid.NewGuid().ToString("N");
        values["count"] = "50";
        Assert.Throws<ArgumentException>(() => store.Save(plugin, values));
        values["count"] = "2";
        values["folder"] = Paths.Root;
        try
        {
            store.Save(plugin, values);
            var file = Assert.Single(Directory.GetFiles(Paths.Plugins));
            Assert.DoesNotContain(values["password"], File.ReadAllText(file), StringComparison.Ordinal);
            Assert.Equal(values, store.Load(plugin));
            var dialog = new ProviderDialog(plugin, "Test plugin", store);
            dialog.Show();
            var secret = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), b => b.PasswordChar != default);
            Assert.True(string.IsNullOrEmpty(secret.Text));
            Assert.Contains("Saved", secret.PlaceholderText);
            using var frame = dialog.CaptureRenderedFrame();
            Assert.NotNull(frame);
            dialog.Close();
        }
        finally { store.Forget(plugin); }
        Assert.Empty(store.Load(plugin)["password"]);
    }

    [AvaloniaFact]
    public void UpdateAllIsDisabledWithoutVerifiedUpdates()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Plugins);
        var button = window.FindControl<Button>("UpdateAll")!;
        Assert.True(button.IsEffectivelyVisible);
        Assert.False(button.IsEffectivelyEnabled);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAllOnlyUpgradesManagedPluginsAndPreservesDisabledState(bool damaged)
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        foreach (var file in new[] { "plugins.json", "plugins.json.sig" })
            File.Copy(Path.Combine(path, file), Path.Combine(Paths.Root, file));
        var feed = new SignedChannel(Paths.Root, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var releases = feed.Catalog();
        var first = releases.Single(r => r.Id == "org.daunloader.igdb");
        var second = releases.Single(r => r.Id == "org.daunloader.tpb");
        foreach (var release in new[] { first, second })
            File.Copy(Path.Combine(path, release.FileName), Path.Combine(Paths.Root, release.FileName));
        if (damaged) File.AppendAllText(Path.Combine(Paths.Root, first.FileName), "changed");

        var state = new SqliteStateStore(Paths);
        var disabled = new InstalledPlugin(first.Id, "0.9.0", false, false);
        var enabled = new InstalledPlugin(second.Id, "0.9.0", true, false);
        var current = new InstalledPlugin("org.fixture.current", "1.0.0", false, false);
        var manual = new InstalledPlugin("org.fixture.manual", "0.9.0", false, true);
        foreach (var item in new[] { disabled, enabled, current, manual }) state.Save(item);
        var model = new ShellViewModel(state, new JsonPreferences(Paths), feed, Paths);
        var window = new MainWindow(model) { Width = 830, Height = 510 };
        window.Show();
        model.Navigate(Page.Plugins);
        var button = window.FindControl<Button>("UpdateAll")!;
        Assert.Equal([first, second], model.PluginUpdates.Select(r => r.Release));
        Assert.True(button.IsEffectivelyEnabled);
        if (!damaged) Capture(window, "update-all");
        button.Focus();
        Press(window, PhysicalKey.Enter);
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        var notes = prompt.FindControl<TextBlock>("Notes")!.Text;
        Assert.Contains(first.DisplayName, notes);
        Assert.Contains(second.DisplayName, notes);
        Assert.DoesNotContain(manual.Id, notes);
        Assert.Equal(4, state.Plugins().Count);
        Assert.Contains(disabled, state.Plugins());
        await ApproveAsync(prompt);
        Assert.Equal(4, model.Plugins.Count);
        Assert.Contains(damaged ? disabled : disabled with { Version = first.Version }, model.Plugins);
        Assert.Contains(enabled with { Version = second.Version }, model.Plugins);
        Assert.Contains(current, model.Plugins);
        Assert.Contains(manual, model.Plugins);
        Assert.Equal(damaged, button.IsEffectivelyEnabled);
        if (damaged)
        {
            Assert.Equal(first, Assert.Single(model.PluginUpdates).Release);
            Assert.Contains(first.DisplayName, model.PluginUpdateStatus);
        }
        else Assert.Equal("Updated 2 plugins.", model.PluginUpdateStatus);
        model.ThemeIndex = (int)BaseTheme.Light;
        Capture(window, damaged ? "update-all-retry" : "update-all-light");
        if (damaged)
        {
            File.Copy(Path.Combine(path, first.FileName), Path.Combine(Paths.Root, first.FileName), overwrite: true);
            ClickControl(window, button);
            var retry = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
            Assert.DoesNotContain(second.DisplayName, retry.FindControl<TextBlock>("Notes")!.Text);
            await ApproveAsync(retry);
            Assert.Contains(disabled with { Version = first.Version }, state.Plugins());
            Assert.False(button.IsEffectivelyEnabled);
        }
        window.Close();

        async Task ApproveAsync(ReleaseDialog dialog)
        {
            dialog.FindControl<Button>("Approve")!.Focus();
            Press(dialog, PhysicalKey.Enter);
            for (var i = 0; model.IsChecking && i < 200; i++) await Task.Delay(20);
            Assert.False(model.IsChecking);
            Assert.Empty(window.OwnedWindows);
        }
    }

    [AvaloniaFact]
    public async Task RepairUsesVerifiedCatalogAndRequiresConfirmation()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var state = new SqliteStateStore(Paths);
        var feed = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var release = feed.Catalog().Single(r => r.Id == "org.daunloader.igdb");
        var installer = new CatalogInstaller(feed, Paths, state);
        installer.Install(release, true);
        var plugin = state.Plugins().Single() with { Enabled = false };
        state.Save(plugin);
        var receipt = Assert.Single(Directory.GetFiles(Paths.Plugins, "*.receipt"));
        File.WriteAllText(receipt, "invalid");
        var model = new ShellViewModel(state, new JsonPreferences(Paths), feed, Paths);
        var window = new MainWindow(model) { Width = 830, Height = 550 };
        window.Show();
        model.Navigate(Page.Plugins);
        window.UpdateLayout();
        Assert.Contains("verify", Assert.Single(model.PluginRows).Problem);
        Assert.Empty(model.PlanAutomaticUpdates());
        Assert.Empty(model.PluginUpdates);
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible &&
            b.Content is "Repair installation");
        Capture(window, "plugin-repair");
        button.Focus();
        Press(window, PhysicalKey.Enter);
        var confirm = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Assert.Equal("invalid", File.ReadAllText(receipt));
        confirm.FindControl<Button>("Approve")!.Focus();
        Press(confirm, PhysicalKey.Enter);
        for (var i = 0; model.IsChecking && i < 200; i++) await Task.Delay(20);
        Assert.False(model.IsChecking);
        Assert.False(Assert.Single(model.PluginRows).CanRepair);
        Assert.Equal(plugin, Assert.Single(state.Plugins()));
        Assert.Equal(release, installer.InstalledRelease(plugin));
        window.Close();
    }

    [AvaloniaFact]
    public void HelpAndHistoryWorkInBothListsAndOfflineForDisabledPlugins()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var state = new SqliteStateStore(Paths);
        var key = File.ReadAllBytes(Path.Combine(path, "public.bin"));
        var feed = new SignedChannel(path, key);
        var release = feed.Catalog()[0];
        new CatalogInstaller(feed, Paths, state).Install(release, true);
        state.Save(new InstalledPlugin(release.Id, release.Version, false, false));
        foreach (var offline in new[] { false, true })
        {
            var catalog = offline ? new SignedChannel(Paths.Root, key) : feed;
            var model = new ShellViewModel(state, new JsonPreferences(Paths), catalog, Paths);
            var window = new MainWindow(model);
            window.Show();
            model.Navigate(Page.Plugins);
            Capture(window, offline ? "plugin-offline" : "plugin-info");
            Assert.Equal(offline, !model.HasCatalog);
            var buttons = window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.DataContext is PluginRow || b.DataContext is CatalogRow row && row.Release == release)
                .Where(b => b.Classes.Contains("version") || b.Classes.Contains("help")).ToArray();
            Assert.Equal(offline ? 2 : 4, buttons.Length);
            foreach (var button in buttons)
            {
                var help = button.Classes.Contains("help");
                button.Focus();
                Press(window, PhysicalKey.Enter);
                var dialog = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
                Assert.Equal(help ? release.Help : release.Changelog, dialog.FindControl<TextBlock>("Notes")!.Text);
                Assert.False(dialog.FindControl<Button>("Approve")!.IsVisible);
                Press(dialog, PhysicalKey.Escape);
                Assert.Empty(window.OwnedWindows);
            }
            Assert.False(Assert.Single(state.Plugins()).Enabled);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void InstalledPluginVersionsLineUpAndSetupHasOneAction()
    {
        var state = new SqliteStateStore(Paths);
        var example = new InstalledPlugin("org.fixture.example", "1.0.0", true, false);
        state.Save(example);
        var model = CreateModel();
        var window = new MainWindow(model) { Width = 830, Height = 600 };
        window.Show();
        model.Navigate(Page.Plugins);
        var installed = window.FindControl<ItemsControl>("InstalledProviders")!;
        installed.ItemsSource = new PluginRow[]
        {
            new(example, null, null, true),
            new(example with { Id = "org.fixture.metadata", Version = "1.12.10" }, null, "Not configured", true),
            new(example with { Id = "org.fixture.files" }, null, null, false),
            new(example with { Id = "org.fixture.archive" }, null, "Unavailable", false)
        };
        foreach (var theme in new[] { BaseTheme.Dark, BaseTheme.Light })
        {
            model.ThemeIndex = (int)theme;
            Capture(window, $"installed-{theme}");
            var buttons = installed.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            var versions = buttons.Where(b => b.Classes.Contains("version")).ToArray();
            Assert.Equal(4, versions.Length);
            Assert.Single(versions.Select(b => b.TranslatePoint(default, window)!.Value.X).Distinct());
            Assert.Single(buttons, b => b.Content as string == "Configure");
            Assert.Single(buttons, b => b.Content as string == "Set up");
            Assert.DoesNotContain(installed.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text is "Configured" or "Not configured");
        }
        window.Close();
    }

    [AvaloniaFact]
    public void PackagedCatalogReview()
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var feed = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), feed, Paths);
        var window = new MainWindow(model);
        window.Show();
        model.Navigate(Page.Plugins);
        Assert.NotEmpty(model.Catalog);
        Assert.Equal(feed.Catalog().Select(p => p.Id).Order(), model.Catalog.Select(p => p.Release.Id).Order());
        Capture(window, "catalog");
        model.ThemeIndex = (int)BaseTheme.Light;
        Capture(window, "catalog-light");
        model.ThemeIndex = (int)BaseTheme.Dark;
        // Only inspect the signed archive. Never read the user's provider credentials in this review.
        foreach (var row in model.Catalog)
        {
            Assert.False(string.IsNullOrWhiteSpace(row.Release.Description));
            Assert.False(string.IsNullOrWhiteSpace(row.Release.Help));
            Assert.StartsWith($"v{row.Release.Version}\n{row.Release.Notes}", row.Release.Changelog, StringComparison.Ordinal);
            Assert.NotEqual(row.Release.Notes, row.Description);
            var state = new SqliteStateStore(Paths);
            var installer = new CatalogInstaller(feed, Paths, state);
            installer.Install(row.Release, true);
            using var handle = installer.OpenProvider(state.Plugins().Single(p => p.Id == row.Release.Id));
            if (row.Release.Access?.Service == true)
            {
                Assert.Null(handle);
                continue;
            }
            Assert.NotNull(handle);
            if (row.Release.IconPng is { } icon) Assert.NotEmpty(Convert.FromBase64String(icon));
            if (handle.Provider is IGameIndexProvider index)
            {
                Assert.True(row.Release.Access!.GameMetadata);
                Assert.Equal("https", index.Index.StoreBase.Scheme);
                Assert.NotNull(index.Validate(new Dictionary<string, string>()));
            }
            if (handle.Provider is IDownloadSource source)
            {
                var store = new ProviderSettings(Paths);
                var values = store.Load(source);
                Assert.Null(source.Validate(values));
                source.Configure(values);
                if (source.Settings is not [{ Kind: SettingKind.Text } field]) continue;
                Assert.Equal(field.Default, values[field.Key]);
                var dialog = new ProviderDialog(source, row.Release.DisplayName, store);
                dialog.Show();
                var box = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
                Assert.Equal(field.Default, box.Text);
                Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Test connection");
                box.Text = "First, Second";
                ClickControl(dialog, dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Save"));
                Assert.False(dialog.IsVisible);
                var reopened = new ProviderDialog(source, row.Release.DisplayName, store);
                reopened.Show();
                Assert.Equal("First, Second", Assert.Single(reopened.GetVisualDescendants().OfType<TextBox>()).Text);
                var reset = reopened.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Reset");
                ClickControl(reopened, reset);
                Assert.Equal("Confirm", reset.Content);
                ClickControl(reopened, reset);
                Assert.False(reopened.IsVisible);
                Assert.Equal(field.Default, store.Load(source)[field.Key]);
            }
            else Assert.NotEmpty(handle.Provider.Settings);
        }
        window.Close();
    }
}
