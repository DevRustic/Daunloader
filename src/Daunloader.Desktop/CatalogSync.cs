// One refresh loop per enabled catalog. The button wakes the same loop as the daily timer.
using System.ComponentModel;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed class CatalogSync(string name) : INotifyPropertyChanged
{
    private TaskCompletionSource? refresh;
    private IndexProgress progress;
    public bool Busy => refresh == null;
    public string ButtonLabel => Busy ? "Refreshing…" : "Refresh now";
    public string RefreshName => $"Refresh {name} titles";
    public string? Error { get; private set; }
    public string Count => progress.Titles == 1 ? "1 title indexed" : $"{progress.Titles:N0} titles indexed";
    public string LastSync => progress.LastSuccess is { } last
        ? $"Last synced {last.ToLocalTime():g}" : "No successful sync yet";
    public string? Summary => Busy ? $"Updating {name} · {Count}" : Error;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Report(IndexProgress value)
    {
        progress = value;
        PropertyChanged?.Invoke(this, new(null));
    }

    public void Refresh() => refresh?.TrySetResult();

    internal async Task WaitAsync(TimeSpan delay, string? failure, CancellationToken token)
    {
        Error = failure == null ? null : $"{name} update failed. {failure}";
        refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChanged?.Invoke(this, new(null));
        try { await refresh.Task.WaitAsync(delay, token); }
        catch (TimeoutException) { }
        finally
        {
            refresh = null;
            Error = null;
            PropertyChanged?.Invoke(this, new(null));
        }
    }
}
