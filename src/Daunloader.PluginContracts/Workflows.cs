// Lets sources ask for choices, use game identifiers and return files for review.
namespace Daunloader.PluginContracts;

public interface IProviderCapabilities
{
    T? GetCapability<T>() where T : class;
}

public static class ProviderExtensions
{
    /// <summary>Look up an optional interface on either a remote provider or a local implementation.</summary>
    public static T? Capability<T>(this IProviderPlugin provider) where T : class =>
        provider is IProviderCapabilities remote ? remote.GetCapability<T>() : provider as T;
}

public sealed record StoreIdentity(string Store, string Id);

public sealed record GameQuery(string Title, string? ProviderId, uint? GameId, int? Year, IReadOnlyList<StoreIdentity> Stores);

/// <summary>Optional source lookup using public metadata from the game the user opened.</summary>
public interface IGameSourceSearch
{
    Task<IReadOnlyList<SourceResult>> FindAsync(GameQuery game, CancellationToken cancellationToken);
}

public interface ISourceWorkflow
{
    Task<WorkflowStep> ContinueAsync(WorkflowRequest request, CancellationToken cancellationToken);
}

/// <summary>State comes from the previous step. Values contains only fields submitted by the user.</summary>
public sealed record WorkflowRequest(string Action, Uri Page, string Title, string SourceKey,
    string? State = null, IReadOnlyDictionary<string, string>? Values = null);

/// <summary>Return a form or menu with actions, a file selection, or just a message.</summary>
public sealed record WorkflowStep
{
    public string Title { get; init; } = "";
    public string? Instructions { get; init; }
    public string? State { get; init; }
    public IReadOnlyList<PluginSetting> Fields { get; init; } = [];
    public IReadOnlyList<SourceOption> Actions { get; init; } = [];
    public IReadOnlyList<SourceFile> Files { get; init; } = [];
}

public enum PluginFailure
{
    Unavailable, NotFound, RateLimited, NeedsBrowser, InvalidResponse, CredentialsRequired, PermissionDenied,
    DependencyUnavailable, Timeout, NoFile
}

/// <summary>Send a reason to the host without forwarding private request data or exception text.</summary>
public sealed class PluginFailureException(PluginFailure reason) : Exception(reason switch
{
    PluginFailure.NotFound => "The requested item could not be found.",
    PluginFailure.RateLimited => "The site is limiting requests. Try again later.",
    PluginFailure.NeedsBrowser => "The site requires browser interaction.",
    PluginFailure.InvalidResponse => "The plugin could not read the response.",
    PluginFailure.CredentialsRequired => "Check the plugin’s credentials in Plugins.",
    PluginFailure.PermissionDenied => "The request needs access the plugin does not have.",
    PluginFailure.DependencyUnavailable => "A required plugin service is unavailable.",
    PluginFailure.Timeout => "The plugin request timed out.",
    PluginFailure.NoFile => "The source did not provide a file.",
    _ => "The plugin is unavailable."
})
{
    public PluginFailure Reason { get; } = reason;
}
