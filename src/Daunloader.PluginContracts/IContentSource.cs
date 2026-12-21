// Lists supported plugin API versions and defines how plugins return collections.
namespace Daunloader.PluginContracts;

public static class PluginApi
{
    public const int Version = 8;
    public static bool Supports(int version) => version is >= 1 and <= Version;
}

/// <summary>Item metadata. The host handles transfers.</summary>
public sealed record ContentItem(string Id, string Title, string Description);

public interface IContentSource
{
    string Id { get; }
    Task<IReadOnlyList<ContentItem>> GetContentAsync(CancellationToken cancellationToken);
}
