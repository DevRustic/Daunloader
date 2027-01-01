// Loads one plugin and dispatches requests from the desktop app.
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Daunloader.PluginContracts;

namespace Daunloader.Hosting;

internal static class Program
{
    internal static async Task<int> Main()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        Console.SetOut(TextWriter.Null);
        try
        {
            var start = Message.Receive(input);
            if (start.Method != "load") return 1;
            var package = start.Get<PackageData>();
            if (OperatingSystem.IsLinux()) LinuxSandbox.Enter();
            else if (!OperatingSystem.IsWindows()) return 1;
            using var broker = new Broker(input, output, package.Services);
            var context = new WorkerContext(package);
            using var entry = new MemoryStream(package.Files[package.Assembly], false);
            var type = context.LoadFromStream(entry).GetExportedTypes().Single(t =>
                !t.IsAbstract && (typeof(IProviderPlugin).IsAssignableFrom(t) || typeof(IContentSource).IsAssignableFrom(t)));
            var instance = type.GetConstructor([typeof(HttpMessageHandler)]) is { } ctor
                ? ctor.Invoke([broker]) : Activator.CreateInstance(type)!;
            using var lifetime = instance as IDisposable;
            if (instance is IServiceConsumer consumer) consumer.Connect(broker);
            var info = instance switch
            {
                IGameIndexProvider catalog => new Description(catalog.Id, "index", [.. catalog.Settings], Index: catalog.Index),
                IGameProvider game => new Description(game.Id, "games", [.. game.Settings], game.IdPrefix),
                IPluginService service => new Description(service.Id, "service", [.. service.Settings]),
                IDownloadSource source => Description.ForSource(source),
                IContentSource content => new Description(content.Id, "collection", []),
                _ => throw new InvalidDataException()
            };
            Message.Send(output, "ok", info);
            while (true)
            {
                var request = Message.Receive(input);
                try
                {
                    var value = await InvokeAsync(instance, request).ConfigureAwait(false);
                    Message.Send(output, "ok", value);
                }
                catch (FileListException ex)
                {
                    Message.Send(output, "listIssue", ex.Issue);
                }
                catch (PluginFailureException ex) when (request.Method == "resolve" && ex.Reason == PluginFailure.NeedsBrowser)
                {
                    Message.Send(output, "resolveIssue", ResolutionIssue.BrowserRequired);
                }
                catch (PluginFailureException ex)
                {
                    Message.Send(output, "failure", ex.Reason);
                }
                catch (Exception ex) when (request.Method == "resolve" && ex is not OutOfMemoryException
                    and not HttpRequestException { StatusCode: not null })
                {
                    var issue = ex switch
                    {
                        InvalidDataException { Message: "Browser access required." } => ResolutionIssue.BrowserRequired,
                        InvalidDataException { Message: "File link unavailable" } => ResolutionIssue.NoLink,
                        InvalidDataException or JsonException or FormatException => ResolutionIssue.InvalidResponse,
                        OperationCanceledException => ResolutionIssue.Timeout,
                        HttpRequestException => ResolutionIssue.Network,
                        _ => ResolutionIssue.Unknown
                    };
                    Message.Send(output, "resolveIssue", issue);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Message.Send(output, "error", ex is HttpRequestException web ? (int?)web.StatusCode : null);
                }
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return 1; }
    }

    private static async Task<object?> InvokeAsync(object instance, Message call)
    {
        var token = CancellationToken.None;
        if (instance is IContentSource collection && call.Method == "collection")
            return await collection.GetContentAsync(token).ConfigureAwait(false);
        var provider = (IProviderPlugin)instance;
        var args = call.Value;
        switch (call.Method)
        {
            case "validate": return provider.Validate(call.Get<Dictionary<string, string>>());
            case "configure":
                provider.Configure(call.Get<Dictionary<string, string>>());
                return (provider as IDownloadSource)?.Sources;
            case "test": await provider.TestAsync(token).ConfigureAwait(false); return null;
            case "index":
                return await ((IGameIndexProvider)provider)
                .ReadPageAsync(args[0].GetInt64(), args[1].GetUInt32(), token).ConfigureAwait(false);
            case "search":
            case "details":
            case "week":
            case "popular":
                var games = (IGameProvider)provider;
                Core.Game[] rows = call.Method switch
                {
                    "search" => [.. await games.SearchAsync(args[0].GetString()!, args[1].GetBoolean(), token).ConfigureAwait(false)],
                    "details" => await games.DetailsAsync(args[0].GetUInt32(), args[1].GetBoolean(), token).ConfigureAwait(false) is { } game ? [game] : [],
                    "week" => [.. await games.WeekAsync(call.Get<DateOnly>(), token).ConfigureAwait(false)],
                    _ => [.. await games.PopularAsync(token).ConfigureAwait(false)]
                };
                var covers = new Dictionary<string, Uri>();
                foreach (var row in rows)
                    if (row.CoverId is { } id && games.CoverUrl(id) is { } url) covers.TryAdd(id, url);
                return new GameBatch(rows, covers);
            case "sources": return await ((IDownloadSource)provider).SearchAsync(call.Get<string>(), token).ConfigureAwait(false);
            case "find": return await ((IGameSourceSearch)provider).FindAsync(call.Get<GameQuery>(), token).ConfigureAwait(false);
            case "workflow": return await ((ISourceWorkflow)provider).ContinueAsync(call.Get<WorkflowRequest>(), token).ConfigureAwait(false);
            case "fileList": return await ((IFileListReader)provider).ReadFileListAsync(call.Get<FileListRequest>(), token).ConfigureAwait(false);
            case "files": return await ((IPackageSource)provider).FilesAsync(call.Get<Uri>(), token).ConfigureAwait(false);
            case "resolve": return await ((IPackageSource)provider).ResolveAsync(call.Get<Uri>(), token).ConfigureAwait(false);
            case "import": return ((IListingImporter)provider).ReadListing(args[0].GetString()!, args[1].GetString()!);
            case "service":
                var service = call.Get<ServiceCall>();
                return await ((IPluginService)provider).InvokeAsync(service.Operation, service.Text, token).ConfigureAwait(false);
            default: throw new InvalidDataException();
        }
    }

    private sealed class WorkerContext(PackageData package) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (!package.Files.TryGetValue(name.Name + ".dll", out var bytes)) return null;
            using var stream = new MemoryStream(bytes, false);
            return LoadFromStream(stream);
        }
    }

    private sealed class Broker(Stream input, Stream output, string[] services) : HttpMessageHandler, IPluginServices, IBrowserAccess
    {
        private readonly Lock gate = new();

        private T Request<T>(string operation, object argument)
        {
            lock (gate)
            {
                Message.Send(output, operation, argument);
                var result = Message.Receive(input);
                if (result.Method == "failure") throw result.Failure();
                if (result.Method != "ok") throw new HttpRequestException("Request unavailable.");
                return result.Get<T>();
            }
        }

        public bool Available(string id) => services.Contains(id, StringComparer.Ordinal);
        public Task<string> CallAsync(string id, string operation, string text, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Available(id)) throw new PluginFailureException(PluginFailure.DependencyUnavailable);
            return Task.FromResult(Request<string>("service", new ServiceCall(id, operation, text)));
        }

        public Task<BrowserReply> BrowseAsync(BrowserRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Request<BrowserReply>("browser", request));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var data = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var result = Request<WebResponse>("network", new WebRequest(request.RequestUri!.AbsoluteUri, request.Method.Method,
                request.Headers.ToDictionary(x => x.Key, x => x.Value.ToArray()), data, request.Content?.Headers.ContentType?.ToString()));
            var response = new HttpResponseMessage((HttpStatusCode)result.Status)
            {
                Content = new ByteArrayContent(result.Data),
                RequestMessage = request
            };
            if (result.ContentType != null) response.Content.Headers.TryAddWithoutValidation("Content-Type", result.ContentType);
            foreach (var (key, values) in result.Headers) response.Headers.TryAddWithoutValidation(key, values);
            return response;
        }
    }
}
