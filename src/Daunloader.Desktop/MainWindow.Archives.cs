// Guides extraction from the archive preview through password prompts, progress and cancellation.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private CancellationTokenSource? extraction;

    private void CancelExtraction(object? sender, RoutedEventArgs e)
    {
        extraction?.Cancel();
        StopExtraction.IsEnabled = false;
        ExtractionAmount.Text = "Canceling…";
    }

    private async Task ExtractSelectionAsync(DownloadJob[] files, bool automatic)
    {
        var plan = model.SelectedArchives(files);
        if (plan.Length == 0)
        {
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(model.WorkToken);
        var token = stop.Token;
        var directory = Path.GetDirectoryName(plan[0].Files[0].FilePath)!;
        var checkedSets = await Task.Run(() => plan.Select(s => ArchiveExtractor.Inspect(s, token)).ToArray(), token);
        foreach (var set in checkedSets.Where(s => s.Problem != null))
        {
            model.MarkArchiveIssue(set);
        }

        var request = new ExtractionRequest(checkedSets.Where(s => s.Problem == null).ToArray(), directory, false, model.CleanArchives);
        if (!automatic)
        {
            var cleanup = model.CleanArchives && checkedSets.All(s => s.Files.All(f => !f.ArchiveKept));
            var preview = new ArchiveDialog(checkedSets, directory, cleanup);
            if (await ShowThemedAsync<ExtractionRequest?>(preview) is not { } selected)
            {
                return;
            }

            request = selected;
        }

        model.Report(null);
        StopExtraction.IsEnabled = true;
        try
        {
            foreach (var (index, set) in request.Sets.Index())
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                extraction = stop;
                var name = request.Sets.Length == 1 ? set.Folder : $"{index + 1}/{request.Sets.Length}   ·   {set.Folder}";
                void Display(ArchiveProgress value)
                {
                    if (extraction == stop && !token.IsCancellationRequested)
                    {
                        ShowExtraction(name, value);
                    }
                }

                async Task<string?> Ask(bool retry)
                {
                    var dialog = new PasswordDialog(set.Files[0].Name, retry);
                    ExtractionTitle.Text = $"Waiting for password   ·   {name}";
                    ExtractionBar.IsIndeterminate = false;
                    ExtractionAmount.Text = "";
                    return await ShowThemedAsync<string?>(dialog);
                }

                Display(new("Verifying", 0, 0, 0));
                await model.ExtractAsync(set.Files, request.Directory, new Progress<ArchiveProgress>(Display),
                    automatic ? null : Ask, request.Large, automatic ? null : request.Cleanup, token);
            }
        }
        finally
        {
            extraction = null;
            ExtractionBar.IsIndeterminate = false;
            ExtractionPanel.IsVisible = false;
        }
    }

    private void ShowExtraction(string name, ArchiveProgress value)
    {
        ExtractionPanel.IsVisible = true;
        ExtractionTitle.Text = $"{value.Phase}   ·   {name}";
        var percent = value.Total > 0 ? value.Bytes * 100d / value.Total : 0;
        ExtractionAmount.Text = value.Total > 0
            ? $"{TransferRow.Size(value.Bytes)} / {TransferRow.Size(value.Total)}   ·   {percent:0}%"
            : value.Entries > 0 ? $"{value.Entries} entries   ·   {TransferRow.Size(value.Bytes)}" : "";
        ExtractionBar.IsIndeterminate = value.Total == 0;
        ExtractionBar.Value = percent;
        StopExtraction.IsEnabled = value.Phase is not ("Finishing" or "Cleaning up");
    }
}
