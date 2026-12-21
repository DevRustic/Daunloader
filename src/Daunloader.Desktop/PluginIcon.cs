// Draws the embedded PNG or a plug symbol if the icon is missing or invalid.
using System.Buffers.Binary;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Daunloader.Desktop;

public sealed class PluginIcon : Control, IDisposable
{
    public static readonly StyledProperty<string?> PngProperty = AvaloniaProperty.Register<PluginIcon, string?>(nameof(Png));
    public string? Png { get => GetValue(PngProperty); set => SetValue(PngProperty, value); }
    private Bitmap? bitmap;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PngProperty && IsLoaded) LoadIcon();
    }

    protected override void OnLoaded(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLoaded(e);
        LoadIcon();
    }

    protected override void OnUnloaded(Avalonia.Interactivity.RoutedEventArgs e)
    {
        Dispose();
        base.OnUnloaded(e);
    }

    private void LoadIcon()
    {
        Dispose();
        InvalidateVisual();
        if (Png is not { Length: > 0 and <= 21848 } value) return;
        try
        {
            var bytes = Convert.FromBase64String(value);
            if (bytes.Length < 33 || BinaryPrimitives.ReadUInt64BigEndian(bytes) != 0x89504E470D0A1A0A ||
                !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 256 ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 256) return;
            using var stream = new MemoryStream(bytes);
            bitmap = new Bitmap(stream);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        if (bitmap != null)
        {
            context.DrawRectangle(Brushes.DimGray, null, rect, 3, 3);
            context.DrawImage(bitmap, rect);
            return;
        }

        var pen = new Pen(Brushes.SlateGray, 1.7);
        var u = rect.Width / 16;
        context.DrawRectangle(null, pen, new Rect(3 * u, 6 * u, 10 * u, 6 * u), 2, 2);
        foreach (var x in new[] { 5, 11 })
            context.DrawLine(pen, new Point(x * u, u), new Point(x * u, 6 * u));
        context.DrawLine(pen, new Point(8 * u, 12 * u), new Point(8 * u, 16 * u));
    }

    public void Dispose()
    {
        bitmap?.Dispose();
        bitmap = null;
    }
}
