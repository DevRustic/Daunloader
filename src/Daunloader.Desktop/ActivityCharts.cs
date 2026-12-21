// Draws the download status ring and speed graph on the dashboard.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Daunloader.Core;

namespace Daunloader.Desktop;

public sealed class ActivityRing : Control
{
    public static readonly StyledProperty<IReadOnlyList<DownloadJob>?> JobsProperty =
        AvaloniaProperty.Register<ActivityRing, IReadOnlyList<DownloadJob>?>(nameof(Jobs));

    static ActivityRing() => AffectsRender<ActivityRing>(JobsProperty);

    public IReadOnlyList<DownloadJob>? Jobs
    {
        get => GetValue(JobsProperty);
        set => SetValue(JobsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Jobs is not { Count: > 0 } jobs)
        {
            return;
        }

        const double thickness = 15;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = (Math.Min(Bounds.Width, Bounds.Height) - thickness) / 2;
        Point OnCircle(double angle) => new(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
        double start = 0;
        foreach (var group in jobs.GroupBy(job => job.State).OrderBy(group => group.Key))
        {
            var key = group.Key == JobState.Completed ? "CompleteBrush" : group.Key + "Brush";
            var pen = new Pen((IBrush)this.FindResource(ActualThemeVariant, key)!, thickness);
            var count = group.Count();
            if (count == jobs.Count)
            {
                context.DrawEllipse(null, pen, center, radius, radius);
                return;
            }

            var sweep = Math.Tau * count / jobs.Count;
            var gap = Math.Min(0.04, sweep / 4);
            var segment = new StreamGeometry();
            using (var path = segment.Open())
            {
                path.BeginFigure(OnCircle(start + gap / 2), false);
                path.ArcTo(OnCircle(start + sweep - gap / 2), new Size(radius, radius), 0,
                    sweep - gap > Math.PI, SweepDirection.Clockwise);
                path.EndFigure(false);
            }

            context.DrawGeometry(null, pen, segment);
            start += sweep;
        }
    }
}

public sealed class SpeedGraph : Control
{
    public static readonly StyledProperty<IReadOnlyList<long>?> SamplesProperty =
        AvaloniaProperty.Register<SpeedGraph, IReadOnlyList<long>?>(nameof(Samples));

    static SpeedGraph() => AffectsRender<SpeedGraph>(SamplesProperty);

    public IReadOnlyList<long>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var grid = new Pen((IBrush)this.FindResource(ActualThemeVariant, "TrackBrush")!);
        var width = Bounds.Width - 4;
        var height = Bounds.Height - 6;
        for (var index = 0; index <= 3; index++)
        {
            var y = 3 + height * index / 3;
            context.DrawLine(grid, new Point(2, y), new Point(width + 2, y));
        }

        if (Samples is not { Count: > 1 } samples || samples.Max() is not (> 0 and var peak))
        {
            return;
        }

        var line = new Pen((IBrush)this.FindResource(ActualThemeVariant, "AccentBrush")!, 2);
        var trace = new StreamGeometry();
        Point At(int i) => new(2 + width * i / (samples.Count - 1), 3 + height * (1 - (double)samples[i] / peak));
        using (var path = trace.Open())
        {
            path.BeginFigure(At(0), false);
            for (var i = 1; i < samples.Count; i++)
            {
                path.LineTo(At(i));
            }

            path.EndFigure(false);
        }

        context.DrawGeometry(null, line, trace);
        context.DrawEllipse(line.Brush, null, At(samples.Count - 1), 2, 2);
    }
}
