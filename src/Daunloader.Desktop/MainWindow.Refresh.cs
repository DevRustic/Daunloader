// Runs manual and timed file checks while the downloads page is visible.
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private long nextFileCheck;
    private bool refreshing;

    private void CheckVisibleDownloads()
    {
        if (!model.ShowQueue || !IsVisible || WindowState == Avalonia.Controls.WindowState.Minimized)
        {
            nextFileCheck = 0;
        }
        else if (model.AutoRefresh && Environment.TickCount64 >= nextFileCheck)
        {
            _ = RefreshVisibleAsync();
        }
    }

    private async void RefreshDownloads(object? sender, RoutedEventArgs e) => await RefreshVisibleAsync();

    private async Task RefreshVisibleAsync()
    {
        if (refreshing || managingFiles || model.IsChecking || exiting)
        {
            return;
        }

        refreshing = true;
        RefreshButton.IsEnabled = false;
        RefreshButton.Content = "Checking…";
        try
        {
            await model.CheckFilesAsync(model.Jobs, false);
        }
        catch (OperationCanceledException)
        {
            // A pending background check can be cancelled on exit.
        }
        catch (SqliteException)
        {
            model.Report("Could not save the file check. Try Refresh again.");
        }
        finally
        {
            refreshing = false;
            nextFileCheck = Environment.TickCount64 + 60000;
            RefreshButton.IsEnabled = true;
            RefreshButton.Content = "Refresh";
        }
    }
}
