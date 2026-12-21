// Releases a provider and its worker resources when the caller is done.
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

public sealed class ProviderHandle(IProviderPlugin provider, PluginRelease release, Action unload) : IDisposable
{
    public IProviderPlugin Provider { get; } = provider;
    public PluginRelease Release { get; } = release;
    private int disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        (Provider as IDisposable)?.Dispose();
        unload();
    }
}
