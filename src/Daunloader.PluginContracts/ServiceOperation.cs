// Gives a service and its consumers one typed definition for each shared operation.
using System.Text.Json;

namespace Daunloader.PluginContracts;

public sealed record ServiceOperation<TRequest, TReply>(string ServiceId, string Name)
    where TRequest : notnull where TReply : notnull
{
    public async Task<TReply> CallAsync(IPluginServices services, TRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        cancellationToken.ThrowIfCancellationRequested();
        if (!services.Available(ServiceId)) throw new PluginFailureException(PluginFailure.DependencyUnavailable);
        var reply = await services.CallAsync(ServiceId, Name, ServiceMessage.Encode(request), cancellationToken).ConfigureAwait(false);
        return ServiceMessage.Decode<TReply>(reply);
    }
}

/// <summary>Register typed callbacks in your service constructor. Existing text services can still implement IPluginService directly.</summary>
public abstract class PluginService(string id) : IPluginService
{
    private readonly Dictionary<string, Func<string, CancellationToken, Task<string>>> handlers = new(StringComparer.Ordinal);

    public string Id { get; } = id;
    public IReadOnlyList<PluginSetting> Settings => [];
    public string? Validate(IReadOnlyDictionary<string, string> values) => null;
    public void Configure(IReadOnlyDictionary<string, string> values) { }
    public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected void Register<TRequest, TReply>(ServiceOperation<TRequest, TReply> operation,
        Func<TRequest, CancellationToken, Task<TReply>> handler)
        where TRequest : notnull where TReply : notnull
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(handler);
        if (operation.ServiceId != Id) throw new ArgumentException("Check the service ID.", nameof(operation));
        RegisterText(operation.Name, async (text, token) =>
        {
            var reply = await handler(ServiceMessage.Decode<TRequest>(text), token).ConfigureAwait(false);
            return ServiceMessage.Encode(reply);
        });
    }

    // Also supports clients that use the original plain text protocol.
    protected void RegisterText(string name, Func<string, CancellationToken, Task<string>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            throw new ArgumentException("Check the operation name.", nameof(name));
        handlers.Add(name, handler);
    }

    public Task<string> InvokeAsync(string operation, string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!handlers.TryGetValue(operation, out var handler)) throw new PluginFailureException(PluginFailure.NotFound);
        return handler(text, cancellationToken);
    }
}

internal static class ServiceMessage
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        MaxDepth = 16,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static string Encode<T>(T value) where T : notnull =>
        Check(JsonSerializer.Serialize(value, Options));

    internal static T Decode<T>(string text) where T : notnull
    {
        try
        {
            return JsonSerializer.Deserialize<T>(Check(text), Options) ?? throw new PluginFailureException(PluginFailure.InvalidResponse);
        }
        catch (JsonException) { throw new PluginFailureException(PluginFailure.InvalidResponse); }
    }

    private static string Check(string text) => text is { Length: > 0 and <= 1_048_576 }
        ? text : throw new PluginFailureException(PluginFailure.InvalidResponse);
}
