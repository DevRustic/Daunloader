// Connects download selections, context menus and keyboard shortcuts to queue actions.
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private bool managingFiles;

    private async void AddLinksClick(object? sender, RoutedEventArgs e)
    {
        var location = model.DownloadDirectory + (model.FolderRule == 0 ? "" : " · " + model.FolderRules[model.FolderRule] + " (first file)");
        var dialog = new AddLinksDialog(location);
        if (await ShowThemedAsync<DownloadBatch?>(dialog) is not { } batch)
        {
            return;
        }

        var destination = model.Destination(batch.Items[0].Source);
        if (DownloadFiles.HasDuplicates(batch.Items, model.Jobs, destination))
        {
            var confirm = new ReleaseDialog("Download another copy?", "One or more links, checksums or file names already appear in this batch, your folder or your queue.",
                "Existing files will be kept.", "Download", false);
            if (await ShowThemedAsync<ReleaseChoice>(confirm) != ReleaseChoice.Approve)
            {
                return;
            }
        }

        if (model.AddPackage(batch.Items, batch.Name))
        {
            Filters.SelectedIndex = 0;
            model.ResetHistory();
            Body.ScrollToEnd();
        }
    }

    private void ResetFilters(object? sender, RoutedEventArgs e)
    {
        Filters.SelectedIndex = 0;
        model.ResetHistory();
    }

    private void ExpandPackage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TransferRow row })
        {
            model.Expand(row.Job.PackageId);
            e.Handled = true;
        }
    }

    private DownloadJob[] Selection(TransferRow? clicked = null)
    {
        var rows = TransferList.SelectedItems!.OfType<TransferRow>().ToArray();
        if (clicked != null && !rows.Contains(clicked))
        {
            TransferList.SelectedItem = clicked;
            rows = [clicked];
        }

        var ids = rows.SelectMany(r => r.Files).Select(j => j.Id).ToHashSet();
        return model.Jobs.Where(j => ids.Contains(j.Id)).ToArray();
    }

    private void SelectionUpdated(object? sender, SelectionChangedEventArgs e)
    {
        var count = Selection().Length;
        SelectedActions.IsVisible = count > 0;
        SelectedActions.Content = $"Actions ({count})";
    }

    private void ShowActions(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button)
        {
            var files = Selection(button.DataContext as TransferRow);
            ShowMenu(button, files);
        }
    }

    private void RowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Border { DataContext: TransferRow row } target)
        {
            e.Handled = true;
            ShowMenu(target, Selection(row), e.TryGetPosition(target, out _));
        }
    }

    private readonly Dictionary<(string Package, string Plugin, string Host), VerificationDialog> siteWindows = [];

    private void StartVerification(object? sender, RoutedEventArgs e) => OpenSite(model.VisibleJobs);

    private void OpenSite(IEnumerable<DownloadJob> selection)
    {
        if (managingFiles || model.IsChecking) return;
        var files = ShellViewModel.VerificationFiles(selection);
        if (files.Length == 0) return;
        var key = (files[0].PackageId, files[0].SourcePlugin!, files[0].Source!.IdnHost);
        if (siteWindows.TryGetValue(key, out var siteWindow))
        {
            siteWindow.WindowState = WindowState.Normal;
            siteWindow.Activate();
            return;
        }
        if (!model.CanOpenSite(files[0]))
        {
            model.Report("Enable the source plugin and check its site permissions to continue.");
            return;
        }

        ISiteView? browser = null;
#if WINDOWS_WEBVIEW
        if (this.TryGetPlatformHandle()?.HandleDescriptor == "HWND") browser = new WindowsSiteView(UserPaths.Current().Cache);
#endif
        var dialog = new VerificationDialog(files, browser, OpenBrowser, model.RunBrowserDownloadAsync,
            () => model.AvailableBrowserSlots, model.CanOpenSite, model.Log);
        ApplyDialogTheme(dialog);
        dialog.Closed += (_, _) => siteWindows.Remove(key);
        siteWindows.Add(key, dialog);
        dialog.Show(this);
    }

    private void ShowMenu(Control button, DownloadJob[] files, bool atPointer = false)
    {
        if (files.Length == 0 || managingFiles)
        {
            return;
        }

        var ids = files.Select(f => f.Id).ToHashSet();
        var menu = new MenuFlyout { Placement = atPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedRight };
        void Option(string header, Action run)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }

        if (files.Any(DownloadScheduler.NeedsVerification))
            Option("Open site…", () => OpenSite(files));

        if (files.Any(f => f.Pending))
        {
            Option("Pause", () => model.Pause(ids, true));
        }

        foreach (var state in new[] { JobState.Paused, JobState.Failed })
        {
            var matching = files.Where(f => f.State == state && f.Source != null).Select(f => f.Id).ToHashSet();
            if (matching.Count > 0)
            {
                Option(state == JobState.Paused ? "Resume" : "Retry", () => model.Pause(matching, false));
            }
        }

        var directory = Path.GetDirectoryName(files[0].FilePath);
        if (directory != null && files.All(f => Path.GetDirectoryName(f.FilePath) == directory))
        {
            Option("Open folder", () => OpenFolder(directory));
        }

        if (files[0].ExtractedTo is { } target && files.All(f => f.ExtractedTo == target))
        {
            if (files.All(f => !f.OutputMissing))
            {
                Option("Open extracted folder", () => OpenFolder(target));
            }

            if (files.All(f => !f.Issue && !f.ArchiveRemoved) && files.Any(f => !f.ArchiveKept))
            {
                Option("Keep archive", () => model.KeepArchives(files));
            }
        }

        if (files is [{ State: JobState.Completed, Condition: FileCondition.Original } torrent] && TorrentTarget.Recognizes(torrent.FilePath))
        {
            Option("Open in torrent client…", () => _ = OfferTorrentAsync(torrent.FilePath));
        }

        var archives = model.SelectedArchives(files);
        if (archives.Length > 0)
        {
            var label = archives.Length > 1 ? "Extract separately to…"
                : archives[0].Files.Any(f => f.ExtractionError != null) ? "Retry extraction…" : "Extract to…";
            Option(label, () => _ = ManageAsync(files, FileAction.Extract));
        }

        if (files.Any(f => f.Error != null))
        {
            Option("Show error details", () => model.Report(string.Join("\n",
                files.Where(f => f.Error != null).Select(f => $"{f.Name} - {f.Error}"))));
        }

        menu.Items.Add(new Separator());
        if (files.All(f => f.State == JobState.Completed))
        {
            if (files.All(f => f.Sha256 != null && !f.ArchiveRemoved))
            {
                Option("Verify SHA-256", () => _ = ManageAsync(files, FileAction.Verify));
            }

            Option("Remove from history", () => _ = ManageAsync(files, FileAction.Forget));
        }

        if (files.All(f => f.Condition == FileCondition.Original))
        {
            Option(files.All(f => f.ExtractedTo != null) ? "Delete archive only…" : "Delete…",
                () => _ = ManageAsync(files, FileAction.Delete));
        }
        FlyoutBase.SetAttachedFlyout(button, menu);
        FlyoutBase.ShowAttachedFlyout(button);
    }

    private void DownloadKeyDown(object? sender, KeyEventArgs e)
    {
        var files = Selection();
        if (files.Length == 0 || e.Source is Button)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Delete when files.All(f => f.Condition == FileCondition.Original):
                _ = ManageAsync(files, FileAction.Delete);
                break;
            case Key.Enter when files.Length == 1:
                OpenFolder(files[0].ExtractedTo ?? Path.GetDirectoryName(files[0].FilePath));
                break;
            case Key.Apps:
            case Key.F10 when e.KeyModifiers == KeyModifiers.Shift:
                ShowMenu(SelectedActions, files);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OpenLocation(object? sender, TappedEventArgs e)
    {
        if (sender is Border { DataContext: TransferRow row } && e.Source is Control source
            && source is not Button && source.FindAncestorOfType<Button>() == null)
        {
            OpenFolder(row.Files[0].ExtractedTo ?? Path.GetDirectoryName(row.Job.FilePath));
            e.Handled = true;
        }
    }

    private void OpenFolder(string? directory)
    {
        try
        {
            if (directory != null && Path.IsPathFullyQualified(directory) && Directory.Exists(directory))
            {
                using var process = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            // Report missing directories and shell failures in the same place.
        }

        model.Report("Could not open this folder. Check that it still exists.");
    }

    private enum FileAction { Forget, Delete, Extract, AutoExtract, Verify }

    private async Task ManageAsync(DownloadJob[] files, FileAction action)
    {
        if (managingFiles || model.IsChecking)
        {
            return;
        }

        managingFiles = true;
        try
        {
            if (action == FileAction.Verify)
            {
                model.Report("Checking SHA-256…");
                await model.CheckFilesAsync(files, true);
                var ids = files.Select(f => f.Id).ToHashSet();
                var success = model.Jobs.Where(j => ids.Contains(j.Id)).All(j => j.Condition == FileCondition.Original);
                model.Report(success ? "SHA-256 verified against the saved checksums." : null);
                return;
            }

            if (action is FileAction.Extract or FileAction.AutoExtract)
            {
                await ExtractSelectionAsync(files, action == FileAction.AutoExtract);
                return;
            }

            var delete = action == FileAction.Delete;
            var heading = files.Length == 1 ? files[0].Name : $"{files.Length} downloads";
            var warning = delete ? "The selected files and partial downloads will be permanently deleted."
                : "The files will stay on your computer.";
            var confirm = new ReleaseDialog(delete ? $"Delete {heading}?" : $"Remove {heading} from history?",
                string.Join("\n", files.Select(f => f.FilePath)), warning, delete ? "Delete" : "Remove", false);
            if (await ShowThemedAsync<ReleaseChoice>(confirm) == ReleaseChoice.Approve)
            {
                model.Report(delete ? "Checking and deleting files…" : "Updating history…");
                await model.RemoveAsync(files.Select(f => f.Id).ToHashSet(), delete);
                model.Report(null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or InvalidDataException or SqliteException or NotSupportedException)
        {
            model.Report(action switch
            {
                FileAction.Verify => "Could not save verification results.",
                FileAction.Extract or FileAction.AutoExtract => "Could not save extraction results or finish archive cleanup.",
                _ => "Some items could not be removed. Check for changed files and access permissions."
            });
        }
        finally
        {
            model.RefreshJobs();
            managingFiles = false;
        }
    }
}
