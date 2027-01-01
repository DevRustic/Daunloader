// Opens source menus, reviews selected downloads and builds plugin settings from declared fields.
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private async void OpenSource(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SourceButton button } || !model.SourceButtons.Contains(button)) return;
        var client = model.Preferences.TorrentClient;
        var menu = button;
        var option = await SelectSourceAsync(menu, client);
        var source = model.SourceFor(button);
        if (source == null) return;
        if (option?.Action == SourceAction.ImportListing && source.Capability<IListingImporter>() is { } importer)
        {
            var imported = await ImportListingAsync(source, importer, button.TitleFor(option));
            if (imported == null || !model.SourceButtons.Contains(button)) return;
            menu = button with { Listings = [imported] };
            option = await SelectSourceAsync(menu, client);
        }
        if (option == null || !model.SourceButtons.Contains(button)) return;
        var title = menu.TitleFor(option);
        var fromWorkflow = option.Action == SourceAction.Workflow;
        if (fromWorkflow)
        {
            var workflow = source.Capability<ISourceWorkflow>();
            if (workflow == null) return;
            var dialog = new WorkflowDialog(source, workflow, button.Source.Info, option, title, OpenBrowser);
            var result = await ShowThemedAsync<WorkflowChoice?>(dialog);
            if (result == null || model.SourceFor(button) != source) return;
            if (result.Files != null && source is IPackageSource package)
            {
                await ReviewFilesAsync(button, package, result.Option, title, result.Files);
                return;
            }
            option = result.Option;
        }
        switch (option.Action)
        {
            case SourceAction.Magnet:
                if (fromWorkflow || !button.HasOptions) await OfferTorrentAsync(option.Target.OriginalString);
                else if (TorrentTarget.Parse(option.Target.OriginalString) is { IsMagnet: true } magnet)
                    LaunchTorrent(magnet, client, false);
                break;
            case SourceAction.Download: await OfferLinkAsync(option.Target, false, button.Source.PluginId); break;
            case SourceAction.Files:
                if (model.SourceFor(button) is IPackageSource provider)
                {
                    await ReviewFilesAsync(button, provider, option, title);
                }
                break;
            case SourceAction.Page: OpenBrowser(option.Target); break;
        }
    }

    private Task<SourceOption?> SelectSourceAsync(SourceButton button, string? client) => button.HasOptions
        ? ShowThemedAsync<SourceOption?>(new SourceDialog(button, client, page => OpenBrowser(page)))
        : Task.FromResult<SourceOption?>(button.Listings[0].Options[0]);

    private async Task<SourceListing?> ImportListingAsync(IDownloadSource provider, IListingImporter importer, string title)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select a saved game listing",
                FileTypeFilter = [new FilePickerFileType("HTML") { Patterns = ["*.html", "*.htm"] }]
            });
            if (files.Count == 0) return null;
            await using var stream = await files[0].OpenReadAsync();
            if (!stream.CanSeek || stream.Length > 4 << 20) throw new InvalidDataException();
            using var reader = new StreamReader(stream);
            var html = await reader.ReadToEndAsync(model.WorkToken);
            var result = await Task.Run(() => importer.ReadListing(title, html), model.WorkToken);
            return SourceListing.From(result, provider) ?? throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            model.Report("Could not find mirrors in this file. Select the saved HTML listing for this game.");
            return null;
        }
    }

    private async Task ReviewFilesAsync(SourceButton button, IPackageSource provider, SourceOption option, string title,
        IReadOnlyList<SourceFile>? files = null)
    {
        var pluginId = button.Source.PluginId;
        var dialog = new SourceFilesDialog(provider, option, title, file => model.Destination(file.Page, pluginId, file.Name), files == null ? OpenBrowser : null, files);
        if (await ShowThemedAsync<DownloadBatch?>(dialog) is not { } batch || model.SourceFor(button) != provider) return;
        var first = batch.Items[0];
        var destination = model.Destination(first.Source, pluginId, first.FileName);
        if (DownloadFiles.HasDuplicates(batch.Items, model.Jobs, destination))
        {
            var confirm = new ReleaseDialog("Download another copy?", "One or more files already exist in this folder or queue.",
                "Existing files will be kept.", "Download", false);
            if (await ShowThemedAsync<ReleaseChoice>(confirm) != ReleaseChoice.Approve) return;
        }
        if (model.SourceFor(button) == provider && model.AddPackage(batch.Items, title, pluginId))
        {
            Filters.SelectedIndex = 0;
            model.ResetHistory();
            model.Navigate(Page.Downloads);
            Body.ScrollToEnd();
        }
    }

    private void OpenStore(object? sender, RoutedEventArgs e)
    {
        var url = (sender as Button)?.DataContext switch
        {
            GameCard card => card.Game.PageUrl,
            StoreLink store => store.Url,
            _ => null
        };
        OpenBrowser(url);
    }

    private void OpenBrowser(Uri? url)
    {
        if (url is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }) return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            model.Report("Could not open the browser.");
        }
    }

    private void RefreshIndex(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CatalogSync sync }) sync.Refresh();
    }

    private async void ConfigurePlugin(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PluginRow row }) return;
        try
        {
            using var handle = model.OpenSettings(row.Plugin);
            if (handle == null) return;
            var dialog = new ProviderDialog(handle.Provider, row.Name, model.StoreFor(row.Plugin));
            if (await ShowThemedAsync<bool>(dialog)) model.ReloadProviders(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            model.CatalogError("Could not open plugin settings. Check the installation and unlock your credential store.");
        }
    }
}

public sealed class ProviderDialog : Window
{
    private readonly IProviderPlugin plugin;
    private readonly ProviderSettings store;
    private readonly PluginFields fields;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel content = new() { Spacing = 12, Margin = new Thickness(24) };


    public ProviderDialog(IProviderPlugin plugin, string name, ProviderSettings store)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(plugin);
        var lifetime = new CancellationTokenSource();
        this.plugin = plugin;
        this.store = store;
        Title = name;
        Width = 470;
        MaxHeight = 500;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = content };
        content.Children.Add(new TextBlock { Text = name, FontSize = 22, FontWeight = FontWeight.SemiBold });
        var saved = store.Load(plugin);
        fields = new PluginFields(this, content);
        foreach (var field in plugin.Settings) fields.Add(field, saved[field.Key]);
        var secrets = plugin.Settings.Any(f => f.Kind == SettingKind.Secret);
        if (secrets && !store.CanPersist(plugin.Id)) status.Text = "Credentials will be kept for this session only.";
        content.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        content.Children.Add(buttons);
        var test = new Button { Content = secrets ? "Test credentials" : "Test connection" };
        var clear = new Button { Content = secrets ? "Forget" : "Reset", IsVisible = plugin.Settings.Any(f => saved[f.Key] != f.Default) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var save = new Button { Content = "Save", IsDefault = true };
        buttons.Children.AddRange([clear, test, cancel, save]);
        cancel.Click += (_, _) => Close(false);
        clear.Click += (_, _) =>
        {
            if (clear.Content as string != "Confirm")
            {
                clear.Content = "Confirm";
                status.Text = secrets ? "Remove the saved settings and credentials?" : "Restore the default settings?";
                return;
            }
            try { store.Forget(plugin); Close(true); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = "Could not reset the plugin."; }
        };
        save.Click += (_, _) =>
        {
            if (Values() is not { } values) return;
            try { store.Save(plugin, values); Close(true); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = "Could not save. Check the credential store and folder permissions."; }
        };
        test.Click += async (_, _) =>
        {
            if (Values() is not { } values) return;
            test.IsEnabled = save.IsEnabled = clear.IsEnabled = false;
            status.Text = "Testing…";
            try
            {
                plugin.Configure(values);
                await plugin.TestAsync(lifetime.Token);
                status.Text = "Connected. Choose Save to apply these settings.";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status.Text = ex is PluginFailureException failure ? failure.Message :
                    ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                    ? "Too many requests. Try again shortly." : "Connection failed. Check your settings and internet access.";
            }
            finally { test.IsEnabled = save.IsEnabled = clear.IsEnabled = true; }
        };
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
    }

    private Dictionary<string, string>? Values()
    {
        var values = fields.Values();
        var invalid = plugin.Settings.FirstOrDefault(f => !f.Accepts(values[f.Key]));
        var error = invalid != null ? $"Check {invalid.Label}." : plugin.Validate(values);
        if (error == null) return values;
        status.Text = error;
        return null;
    }
}
