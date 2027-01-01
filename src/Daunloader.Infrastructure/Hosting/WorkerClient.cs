// Sends requests to a plugin worker and routes its network and service calls.
using System.Diagnostics;
using System.Text.Json;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Hosting;

internal sealed class WorkerClient : IDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly PackageData package;
    private readonly PluginAccess? access;
    private readonly RecoveryLog? log;
    private readonly IReadOnlyDictionary<string, WorkerClient> services;
    private readonly CancellationTokenSource lifetime = new();
    private WorkerProcess? worker;
    private int disposed;
    private Dictionary<string, string>? configuration;
    internal Description Info { get; }
    internal bool Allows(Uri url) => NetworkBroker.Allowed(access, url);

    internal WorkerClient(PackageData package, PluginAccess? access, IReadOnlyDictionary<string, WorkerClient> services,
        int apiVersion = PluginApi.Version, RecoveryLog? log = null)
    {
        SignedChannel.CheckAccess(access);
        this.package = package;
        this.log = log;
        this.access = access;
        this.services = services;
        try
        {
            Info = Call<Description>("load", package);
            if (Info.Id != package.Id || Info.Settings == null || Info.Settings.Length > 64 ||
                Info.Settings.Any(f => string.IsNullOrWhiteSpace(f.Key) || f.Key.Contains('/') || f.Key.Contains('\\')))
                throw new InvalidDataException("Invalid worker identity or settings.");
            if (Info.Kind is not ("source" or "package") && Info.Features != SourceFeatures.None ||
                Info.Kind != "package" && Info.Features.HasFlag(SourceFeatures.FileList))
                throw new InvalidDataException("Inconsistent source capabilities.");
            if (Info.Kind == "index" && (apiVersion < 9 || Info.Index is not
                {
                    Store.Length: > 0 and <= 80,
                    Prefix.Length: > 0 and <= 32, StoreBase:
                    {
                        IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
                        UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0
                    }
                } index ||
                !index.Prefix.All(char.IsAsciiLetterOrDigit) || !index.StoreBase.AbsolutePath.EndsWith('/') ||
                !Allows(index.StoreBase)))
                throw new InvalidDataException("Invalid catalog descriptor or API version.");
            if (apiVersion < 6 && Info.Features.HasFlag(SourceFeatures.FileList) ||
                apiVersion < 7 && (Info.Features & (SourceFeatures.Workflow | SourceFeatures.GameSearch)) != 0)
                throw new InvalidDataException("Provider capabilities require a newer manifest API version.");
            if (access == null ? Info.Kind != "collection" : (access.Service != (Info.Kind == "service")
                || Info.Settings.Any(f => f.Kind == SettingKind.Secret) && !access.Credentials
                || Info.Kind is "source" or "package" && !access.Downloads
                || Info.Kind is "games" or "index" && !access.GameMetadata))
                throw new InvalidDataException("Provider lacks a required permission.");
        }
        catch { Dispose(); throw; }
    }

    internal T Call<T>(string operation, object? value) =>
        InvokeAsync<T>(operation, value, CancellationToken.None).GetAwaiter().GetResult();

    internal async Task<T> InvokeAsync<T>(string operation, object? value, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(operation is "load" or "configure" or "validate" ? 5 : 45));
        await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Execute<T>(operation, value, timeout.Token), timeout.Token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private T Execute<T>(string operation, object? value, CancellationToken token)
    {
        if (worker?.Exited == true) Reset();
        var fresh = worker == null;
        worker ??= WorkerProcess.Start(package.Id);
        using var registration = token.Register(worker.Stop);
        try
        {
            if (fresh && operation != "load")
            {
                var restarted = Exchange("load", package, token).Get<Description>();
                if (restarted.Id != Info.Id || restarted.Kind != Info.Kind || restarted.Features != Info.Features)
                    throw new InvalidDataException("Plugin capabilities changed after restart.");
                if (configuration != null) Exchange("configure", configuration, token);
            }
            var reply = Exchange(operation, value, token);
            if (operation == "configure") configuration = new((IReadOnlyDictionary<string, string>)value!);
            return reply.Get<T>();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not HttpRequestException and not FileListException
            and not ResolutionException and not PluginFailureException)
        {
            Reset();
            token.ThrowIfCancellationRequested();
            if (operation == "resolve") throw new ResolutionException(ResolutionIssue.WorkerStopped, inner: ex);
            throw new IOException("Plugin worker stopped. Retry the operation.", ex);
        }
    }

    private Message Exchange(string operation, object? value, CancellationToken token)
    {
        var current = worker!;
        Message.Send(current.Output, operation, value);
        int? lastStatus = null;
        ResolutionException? denied = null;
        while (true)
        {
            var reply = Message.Receive(current.Input);
            if (reply.Method == "ok") return reply;
            if (reply.Method == "failure") throw reply.Failure();
            if (operation is "files" or "fileList" && reply.Method == "listIssue")
                throw new FileListException(reply.Get<FileListIssue>());
            if (operation == "resolve" && reply.Method == "resolveIssue")
            {
                var issue = reply.Get<ResolutionIssue>();
                if (issue == ResolutionIssue.Network && denied != null) throw denied;
                throw new ResolutionException(Enum.IsDefined(issue) ? issue : ResolutionIssue.Unknown, lastStatus);
            }
            if (reply.Method == "error")
            {
                if (reply.Value.ValueKind == JsonValueKind.Number && reply.Value.TryGetInt32(out var code)) throw new HttpRequestException("Provider request failed.", null, (System.Net.HttpStatusCode)code);
                throw new InvalidDataException("Plugin operation failed.");
            }
            token.ThrowIfCancellationRequested();
            object result;
            try
            {
                result = reply.Method switch
                {
                    "network" => Fetch(operation, reply.Get<WebRequest>(), token),
                    "service" => Route(reply.Get<ServiceCall>(), token),
                    "browser" => Browse(reply.Get<BrowserRequest>(), token),
                    _ => throw new InvalidDataException()
                };
            }
            catch (PluginFailureException ex) when (reply.Method is "service" or "browser" && !token.IsCancellationRequested)
            {
                Message.Send(current.Output, "failure", ex.Reason);
                continue;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                if (operation == "resolve")
                {
                    var issue = reply.Method == "service" ? ResolutionIssue.Dependency : ex switch
                    {
                        OperationCanceledException => ResolutionIssue.Timeout,
                        HttpRequestException => ResolutionIssue.Network,
                        _ => ResolutionIssue.Denied
                    };
                    denied = new ResolutionException(issue, inner: ex);
                }
                Message.Send(current.Output, "denied", null);
                continue;
            }
            if (result is WebResponse web)
            {
                lastStatus = web.Status;
                denied = null;
            }
            Message.Send(current.Output, "ok", result);
        }
    }

    private WebResponse Fetch(string operation, WebRequest request, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        WebResponse? response = null;
        try
        {
            response = NetworkBroker.SendAsync(access, request, token).GetAwaiter().GetResult();
            return response;
        }
        finally
        {
            log?.RecordSourceResponse(package.Id, access, operation, request, response,
                (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    private string Route(ServiceCall call, CancellationToken token)
    {
        if (call.Operation is not { Length: > 0 and <= 80 } || call.Text is not { Length: <= 1_048_576 } ||
            access?.Requires.Any(need => need.Id == call.Id) != true || !services.TryGetValue(call.Id, out var service)) throw new InvalidDataException();
        var result = service.InvokeAsync<string>("service", call, token).GetAwaiter().GetResult();
        return result is { Length: <= 1_048_576 } ? result : throw new InvalidDataException();
    }

    private BrowserReply Browse(BrowserRequest request, CancellationToken token)
    {
        if (request is null || !Uri.TryCreate(request.Url, UriKind.Absolute, out var url) ||
            !NetworkBroker.BrowserAllowed(access, url) || request.TimeoutSeconds is < 1 or > 30 ||
            request.Script is { Length: > 4096 } || request.WaitFor is { Length: > 4096 } ||
            request.Referer is { Length: > 2048 } || request.Referer is { } refererText &&
            (!Uri.TryCreate(refererText, UriKind.Absolute, out var referer) || !NetworkBroker.BrowserAllowed(access, referer)))
            throw new PluginFailureException(PluginFailure.PermissionDenied);
        return HostBrowser.BrowseAsync(request with { Url = url.AbsoluteUri }, token).GetAwaiter().GetResult();
    }

    private void Reset()
    {
        worker?.Dispose();
        worker = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        gate.Wait();
        try { Reset(); configuration = null; }
        finally { gate.Release(); }
        lifetime.Dispose();
        gate.Dispose();
    }
}
