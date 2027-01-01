// Handles dashboard reordering, game navigation and the weekly calendar animation.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;

namespace Daunloader.Desktop;

public sealed partial class MainWindow
{
    private Vector rootOffset;
    private Vector listOffset;

    private void ApplyDashboardOrder()
    {
        var sections = DashboardPanel.Children;
        for (var i = 0; i < model.DashboardRows.Count; i++)
        {
            var view = model.DashboardRows[i].Section switch
            {
                DashboardSection.Activity => ActivitySection,
                DashboardSection.Popular => PopularSection,
                DashboardSection.Calendar => CalendarSection,
                DashboardSection.Recent => RecentSection,
                _ => throw new InvalidOperationException()
            };
            var current = sections.IndexOf(view);
            if (current != i)
            {
                sections.Move(current, i);
            }
        }
    }

    private ItemsControl OrderList(object? row) => row switch
    {
        MetadataRow => MetadataOrder,
        SourceRow => SourceOrder,
        _ => SectionOrder
    };
    private Grid[] orderViews = [];
    private IPointer? dragPointer;
    private Point dragOrigin;
    private int dragFrom;
    private int dragTo;

    private void BeginReorder(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border grip || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || dragPointer != null)
        {
            return;
        }

        var list = OrderList(grip.DataContext);
        orderViews = list.GetVisualDescendants().OfType<Grid>().Where(item => item.Classes.Contains("sectionOption"))
            .OrderBy(item => item.TranslatePoint(default, list)?.Y).ToArray();
        dragFrom = dragTo = Array.FindIndex(orderViews, row => row.DataContext == grip.DataContext);
        if (dragFrom < 0)
        {
            orderViews = [];
            return;
        }

        dragOrigin = e.GetPosition(list);
        dragPointer = e.Pointer;
        grip.Focus();
        e.Pointer.Capture(grip);
        orderViews[dragFrom].Classes.Add("moving");
        orderViews[dragFrom].ZIndex = 1;
        e.Handled = true;
    }

    private void DragSection(object? sender, PointerEventArgs e)
    {
        if (dragPointer != e.Pointer)
        {
            return;
        }

        var list = OrderList(orderViews[dragFrom].DataContext);
        var height = list.Bounds.Height / orderViews.Length;
        var delta = Math.Clamp(e.GetPosition(list).Y - dragOrigin.Y, -dragFrom * height, (orderViews.Length - 1 - dragFrom) * height);
        dragTo = dragFrom + (int)Math.Round(delta / height);
        for (var i = 0; i < orderViews.Length; i++)
        {
            var y = i == dragFrom ? delta : i > dragFrom && i <= dragTo ? -height : i < dragFrom && i >= dragTo ? height : 0;
            orderViews[i].RenderTransform = new TranslateTransform(0, y);
        }

        e.Handled = true;
    }

    private void DropSection(object? sender, PointerReleasedEventArgs e)
    {
        if (dragPointer != e.Pointer || sender is not Border { DataContext: { } row })
        {
            return;
        }

        var list = OrderList(row);
        var point = e.GetPosition(list);
        var move = dragTo - dragFrom;
        EndReorder();
        if (new Rect(list.Bounds.Size).Contains(point))
        {
            MoveSection(row, move);
        }

        e.Handled = true;
    }

    private void CancelReorder(object? sender, PointerCaptureLostEventArgs e) => EndReorder();

    private void EndReorder()
    {
        foreach (var view in orderViews)
        {
            view.RenderTransform = null;
            view.Classes.Remove("moving");
            view.ZIndex = 0;
        }

        orderViews = [];
        var pointer = dragPointer;
        dragPointer = null;
        pointer?.Capture(null);
    }

    private void ReorderKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && dragPointer != null)
        {
            EndReorder();
            e.Handled = true;
        }
        else if (e.Key is Key.Up or Key.Down && dragPointer == null && sender is Border { DataContext: { } row })
        {
            MoveSection(row, e.Key == Key.Up ? -1 : 1);
            e.Handled = true;
        }
    }

    private void MoveSection(object row, int direction)
    {
        if (row is DashboardRow dashboard) model.MoveSection(dashboard.Section, direction);
        if (row is SourceRow source) model.MoveSource(source, direction);
        if (row is MetadataRow metadata) model.MoveMetadata(metadata, direction);
        Dispatcher.UIThread.Post(() => OrderList(row).GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(grip => grip.Classes.Contains("grip") && (grip.DataContext, row) switch
            {
                (DashboardRow a, DashboardRow b) => a.Section == b.Section,
                (SourceRow a, SourceRow b) => a.Key == b.Key,
                (MetadataRow a, MetadataRow b) => a.Id == b.Id,
                _ => false
            })?.Focus(), DispatcherPriority.Loaded);
    }

    private void RememberRoot()
    {
        if (!model.Browsing)
        {
            rootOffset = Body.Offset;
        }
    }

    private void ViewPopular(object? sender, RoutedEventArgs e)
    {
        RememberRoot();
        model.ViewPopular();
        Body.ScrollToHome();
    }

    private void ViewReleases(object? sender, RoutedEventArgs e)
    {
        RememberRoot();
        model.ViewReleases();
        Body.ScrollToHome();
    }

    private void OpenGame(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GameCard game })
        {
            RememberRoot();
            listOffset = Body.Offset;
            model.OpenGame(game);
            Body.ScrollToHome();
        }
    }

    private void DiscoveryBackClick(object? sender, RoutedEventArgs e) => ReturnFromDiscovery();

    private void SearchTitle(object? sender, RoutedEventArgs e)
    {
        listOffset = Body.Offset;
        model.SearchTitle();
        Body.ScrollToHome();
        DiscoveryBack.Focus();
    }

    private void TitleKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !model.CanSearchTitle) return;
        SearchTitle(sender, e);
        e.Handled = true;
    }

    private void ReturnFromDiscovery()
    {
        model.GoBack();
        var offset = model.Browsing ? listOffset : rootOffset;
        Dispatcher.UIThread.Post(() => Body.Offset = offset, DispatcherPriority.Loaded);
    }

    private DispatcherTimer? slide;

    private async void SlideWeek(int direction)
    {
        var before = model.WeekGames;
        var distance = WeekViewport.Bounds.Width;
        await model.ChangeWeekAsync(direction);
        if (ReferenceEquals(before, model.WeekGames) || before.Count == 0 || model.WeekGames.Count == 0 || distance <= 0)
        {
            return;
        }

        slide?.Stop();
        if (before[0].Game.ReleaseDate > model.WeekGames[0].Game.ReleaseDate)
        {
            distance = -distance;
        }

        var incoming = new TranslateTransform(distance, 0);
        var outgoing = new TranslateTransform();
        WeekStrip.RenderTransform = incoming;
        OutgoingWeek.ItemsSource = before;
        OutgoingWeek.RenderTransform = outgoing;
        OutgoingWeek.IsVisible = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        slide = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        slide.Tick += (_, _) =>
        {
            var time = Math.Clamp(clock.Elapsed.TotalMilliseconds / 245, 0, 1);
            incoming.X = distance * Math.Pow(1 - time, 3);
            outgoing.X = incoming.X - distance;
            if (time >= 1 || !WeekViewport.IsEffectivelyVisible)
            {
                FinishSlide();
            }
        };
        slide.Start();
    }

    private void FinishSlide()
    {
        slide?.Stop();
        slide = null;
        WeekStrip.RenderTransform = null;
        OutgoingWeek.IsVisible = false;
        OutgoingWeek.ItemsSource = null;
        OutgoingWeek.RenderTransform = null;
    }

    private void Previous(object? sender, RoutedEventArgs e) => SlideWeek(-1);
    private void Next(object? sender, RoutedEventArgs e) => SlideWeek(1);
    private void Today(object? sender, RoutedEventArgs e) => SlideWeek(0);
}
