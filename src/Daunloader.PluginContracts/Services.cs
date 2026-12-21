// Defines plugin permissions and how plugins call their shared dependencies.
namespace Daunloader.PluginContracts;

/// <summary>Optional interface for providers which call declared text services.</summary>
public interface IServiceConsumer
{
    void Connect(IPluginServices services);
}

public interface IPluginServices
{
    bool Available(string id);
    Task<string> CallAsync(string id, string operation, string text, CancellationToken cancellationToken);
}

/// <summary>A service has no access to the caller's host, settings or credentials.</summary>
public interface IPluginService : IProviderPlugin
{
    Task<string> InvokeAsync(string operation, string text, CancellationToken cancellationToken);
}

public sealed record ServiceDependency(string Id, string Minimum, string? Before = null, bool Optional = false)
{
    public bool Accepts(string version) => Version.Parse(version) >= Version.Parse(Minimum)
        && (Before == null || Version.Parse(version) < Version.Parse(Before));
}

public sealed record PluginAccess
{
    public bool Service { get; init; }
    public bool Browser { get; init; }
    public bool Credentials { get; init; }
    public bool Downloads { get; init; }
    public bool GameMetadata { get; init; }
    public string[] Domains { get; init; } = [];
    public ServiceDependency[] Requires { get; init; } = [];

    public bool Equals(PluginAccess? other) => other != null && Service == other.Service && Browser == other.Browser &&
        Credentials == other.Credentials && Downloads == other.Downloads && GameMetadata == other.GameMetadata &&
        Domains.SequenceEqual(other.Domains) && Requires.SequenceEqual(other.Requires);
    public override int GetHashCode() => HashCode.Combine(Service, Browser, Credentials, Downloads, GameMetadata, Domains.Length, Requires.Length);
}
