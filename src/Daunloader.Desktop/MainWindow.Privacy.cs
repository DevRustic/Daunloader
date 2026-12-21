// Confirms each cleanup separately so clearing history never removes downloaded files.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private async void ClearPrivateData(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || managingFiles || prompting) return;
        var note = button == ClearHistory ? "Downloaded files and unfinished packages will stay in place."
            : button == ClearBrowser ? "This signs you out of sites in the embedded browser."
            : "This can’t be undone.";
        var dialog = new ReleaseDialog($"{button.Content}?", note, "", "Clear", false);
        if (await ShowThemedAsync<ReleaseChoice>(dialog) != ReleaseChoice.Approve || exiting) return;
        if (managingFiles)
        {
            model.Report("Wait for the current file operation to finish.");
            return;
        }
        managingFiles = true;
        try
        {
            if (button == ClearHistory) await model.ClearHistoryAsync();
            else if (button == ClearBrowser) await model.ClearBrowserDataAsync();
            else if (button == ClearLogs)
            {
                model.Log?.Clear();
                model.Report("Logs cleared.");
            }
            else
            {
                model.Report("Recent searches cleared.");
                model.ForgetSearch(null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            model.Report("Could not clear this data. Check access to the app data folder.");
        }
        finally { managingFiles = false; }
    }

    private async void ShowChangelog(object? sender, RoutedEventArgs e) =>
        await ShowThemedAsync<ReleaseChoice>(new ReleaseDialog("What’s new in Daunloader", Changelog()));

    internal static string Changelog()
    {
        using var input = typeof(App).Assembly.GetManifestResourceStream("Daunloader.Changelog")!;
        using var reader = new StreamReader(input);
        var lines = reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n');
        var version = typeof(App).Assembly.GetName().Version!.ToString(3);
        if (!lines.Contains($"## {version}") && Array.IndexOf(lines, "## Unreleased") is >= 0 and var pending)
            lines[pending] = $"## {version}";
        return string.Join('\n', lines
            .SkipWhile(line => !line.StartsWith("## ", StringComparison.Ordinal) || line == "## Unreleased")
            .Select(line => line.StartsWith("## ", StringComparison.Ordinal) ? $"v{line[3..]}" : line)).Trim();
    }
}
