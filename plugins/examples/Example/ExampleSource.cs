using Daunloader.PluginContracts;

namespace Daunloader.Example;

public sealed class ExampleSource : IContentSource
{
    public string Id => "org.daunloader.example";

    public Task<IReadOnlyList<ContentItem>> GetContentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<ContentItem>>(
            [new("fixture-1", "Test collection", "Local metadata supplied by the Daunloader test fixture.")]);
    }
}
