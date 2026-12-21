// Shares one speed limit across all active downloads.
using System.Diagnostics;

namespace Daunloader.Infrastructure;

// All workers share one clock. Charge each block before writing it, including the first block.
internal sealed class TransferBudget : IDisposable
{
    private readonly SemaphoreSlim turn = new(1, 1);
    private long next;
    public volatile int KiB;

    public async ValueTask WaitAsync(int bytes, CancellationToken token)
    {
        if (KiB == 0)
        {
            return;
        }

        await turn.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var rate = KiB;
            if (rate == 0)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            next = Math.Max(next, now - Stopwatch.Frequency / 40) + (long)bytes * Stopwatch.Frequency / (rate * 1024);
            var delay = Stopwatch.GetElapsedTime(now, next);
            if (delay >= TimeSpan.FromMilliseconds(10))
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        finally
        {
            turn.Release();
        }
    }

    public void Dispose() => turn.Dispose();
}
