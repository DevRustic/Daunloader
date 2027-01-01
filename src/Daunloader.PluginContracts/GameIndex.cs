// A catalog plugin supplies pages of public titles. The host stores and searches them.
namespace Daunloader.PluginContracts;

public sealed record GameIndexInfo(string Prefix, string Store, Uri StoreBase);
public sealed record GameIndexEntry(uint Id, string Title);
public sealed record GameIndexPage(GameIndexEntry[] Entries, uint? Next);

public interface IGameIndexProvider : IProviderPlugin
{
    GameIndexInfo Index { get; }

    /// <summary>Read entries changed since a Unix timestamp, continuing after the previous page's cursor.</summary>
    Task<GameIndexPage> ReadPageAsync(long since, uint after, CancellationToken cancellationToken);
}
