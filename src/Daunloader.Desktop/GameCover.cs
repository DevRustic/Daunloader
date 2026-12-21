// Loads cover art for visible games and frees it as they scroll away.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Daunloader.Desktop;

public sealed class GameCover : Control, IDisposable
{
    public static readonly StyledProperty<Uri?> SourceProperty =
        AvaloniaProperty.Register<GameCover, Uri?>(nameof(Source));
    private static readonly HttpClient Artwork = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = Hosting.NetworkBroker.ConnectAsync
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2 << 20
    };
    private static readonly SemaphoreSlim Slots = new(4);
    private CancellationTokenSource? pending;
    private bool visible;
    private Bitmap? artwork;
    public Uri? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    public GameCover()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            visible = e.EffectiveViewport.Intersects(new Rect(Bounds.Size));
            UpdateCover();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty || change.Property == IsVisibleProperty)
        {
            Release();
            UpdateCover();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        visible = false;
        Release();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        if (artwork == null)
        {
            var bounds = new Rect(Bounds.Size);
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(25, 128, 128, 128)), null, bounds, 5, 5);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(125, 128, 128, 128)), 1.5);
            var center = bounds.Center;
            context.DrawRectangle(null, pen, new Rect(center.X - 13, center.Y - 10, 26, 20), 2, 2);
            context.DrawEllipse(null, pen, new Point(center.X + 6, center.Y - 4), 2, 2);
            context.DrawLine(pen, new Point(center.X - 12, center.Y + 6), new Point(center.X - 4, center.Y - 2));
            context.DrawLine(pen, new Point(center.X - 4, center.Y - 2), new Point(center.X + 8, center.Y + 10));
        }
        else context.DrawImage(artwork, new Rect(Bounds.Size));
    }

    public void Dispose() => Release();

    private void Release()
    {
        pending?.Cancel();
        pending?.Dispose();
        pending = null;
        artwork?.Dispose();
        artwork = null;
        InvalidateVisual();
    }

    private async void UpdateCover()
    {
        if (!visible || !IsEffectivelyVisible)
        {
            Release();
            return;
        }
        if (pending != null || Source is not { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0, IsDefaultPort: true } url) return;
        pending = new CancellationTokenSource();
        var token = pending.Token;
        try
        {
            await Slots.WaitAsync(token);
            try
            {
                var bytes = await Artwork.GetByteArrayAsync(url, token);
                if (!token.IsCancellationRequested)
                {
                    using var stream = new MemoryStream(bytes);
                    artwork = Bitmap.DecodeToWidth(stream, 264);
                    InvalidateVisual();
                }
            }
            finally { Slots.Release(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The title remains usable when artwork is unavailable.
        }
    }
}
