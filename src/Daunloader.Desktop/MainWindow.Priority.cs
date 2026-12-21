// Moves whole packages in the queue by dragging or using arrow keys.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private Border? dropTarget;

    private void BeginPriority(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border grip && e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
        {
            grip.Focus();
            e.Pointer.Capture(grip);
            e.Handled = true;
        }
    }

    private void DragPriority(object? sender, PointerEventArgs e)
    {
        if (sender is not Border grip || e.Pointer.Captured != grip)
        {
            return;
        }

        HighlightTarget(TransferList.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("queueRow") && new Rect(b.Bounds.Size).Contains(e.GetPosition(b))));
        e.Handled = true;
    }

    private void HighlightTarget(Border? target)
    {
        dropTarget?.Classes.Remove("drop");
        dropTarget = target;
        target?.Classes.Add("drop");
    }

    private void CancelPriority(object? sender, PointerCaptureLostEventArgs e) => HighlightTarget(null);

    private void DropPriority(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is Border { DataContext: TransferRow row } grip && e.Pointer.Captured == grip)
        {
            var target = dropTarget?.DataContext as TransferRow;
            e.Pointer.Capture(null);
            HighlightTarget(null);
            if (target != null && new Rect(TransferList.Bounds.Size).Contains(e.GetPosition(TransferList)))
            {
                model.MoveDownload(row.Job.PackageId, target.Job.PackageId);
            }

            e.Handled = true;
        }
    }

    private void PriorityKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down && sender is Border { DataContext: TransferRow row })
        {
            var order = model.Rows.Select(r => r.Job.PackageId).Distinct().ToList();
            var id = row.Job.PackageId;
            var next = order.IndexOf(id) + (e.Key == Key.Up ? -1 : 1);
            if (next >= 0 && next < order.Count)
            {
                model.MoveDownload(id, order[next]);
                Dispatcher.UIThread.Post(() => TransferList.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Classes.Contains("priority") && b.DataContext is TransferRow r && r.Job.PackageId == id)
                    ?.Focus(), DispatcherPriority.Loaded);
            }

            e.Handled = true;
        }
    }
}
