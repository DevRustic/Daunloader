// Turns calls to provider interfaces into requests for the plugin worker.
using Daunloader.Core;
using Daunloader.PluginContracts;

namespace Daunloader.Hosting;

internal class RemoteProvider(WorkerClient client) : IProviderPlugin, IProviderCapabilities
{
    protected WorkerClient Client => client;
    private readonly Dictionary<Type, object> capabilities = Adapters(client);
    public string Id => client.Info.Id;
    public IReadOnlyList<PluginSetting> Settings => client.Info.Settings;
    public string? Validate(IReadOnlyDictionary<string, string> values) => client.Call<string?>("validate", values);
    public virtual void Configure(IReadOnlyDictionary<string, string> values) => client.Call<object?>("configure", values);
    public Task TestAsync(CancellationToken cancellationToken) => client.InvokeAsync<object?>("test", null, cancellationToken);

    public T? GetCapability<T>() where T : class => this as T ?? capabilities.GetValueOrDefault(typeof(T)) as T;

    private static Dictionary<Type, object> Adapters(WorkerClient worker)
    {
        var features = worker.Info.Features;
        Dictionary<Type, object> result = [];
        if (features.HasFlag(SourceFeatures.ImportListing)) result.Add(typeof(IListingImporter), new Importer(worker));
        if (features.HasFlag(SourceFeatures.FileList)) result.Add(typeof(IFileListReader), new Reader(worker));
        if (features.HasFlag(SourceFeatures.Workflow)) result.Add(typeof(ISourceWorkflow), new Workflow(worker));
        if (features.HasFlag(SourceFeatures.GameSearch)) result.Add(typeof(IGameSourceSearch), new GameSearch(worker));
        return result;
    }

    internal static RemoteProvider Create(WorkerClient worker) => worker.Info.Kind switch
    {
        "games" => new Games(worker),
        "index" => new IndexProvider(worker),
        "source" => new Source(worker),
        "package" => new Package(worker),
        _ => throw new InvalidDataException("Not a provider.")
    };

    private sealed class IndexProvider(WorkerClient worker) : RemoteProvider(worker), IGameIndexProvider
    {
        public GameIndexInfo Index => Client.Info.Index!;
        public Task<GameIndexPage> ReadPageAsync(long since, uint after, CancellationToken cancellationToken) =>
            Client.InvokeAsync<GameIndexPage>("index", new object[] { since, after }, cancellationToken);
    }

    private sealed class Games(WorkerClient worker) : RemoteProvider(worker), IGameProvider
    {
        public string IdPrefix => Client.Info.Prefix!;
        private readonly Dictionary<string, Uri> covers = [];

        public Uri? CoverUrl(string? coverId)
        {
            lock (covers) return coverId == null ? null : covers.GetValueOrDefault(coverId);
        }

        private async Task<IReadOnlyList<Game>> FetchAsync(string method, object? value, CancellationToken token)
        {
            var batch = await Client.InvokeAsync<GameBatch>(method, value, token).ConfigureAwait(false);
            lock (covers)
            {
                foreach (var (id, url) in batch.Covers)
                {
                    if (!Client.Allows(url)) continue;
                    if (covers.Count >= 512) covers.Remove(covers.Keys.First());
                    covers[id] = url;
                }
            }
            return batch.Games;
        }

        public Task<IReadOnlyList<Game>> SearchAsync(string query, bool suggestions, CancellationToken cancellationToken) =>
            FetchAsync("search", new object[] { query, suggestions }, cancellationToken);
        public async Task<Game?> DetailsAsync(uint id, bool steam, CancellationToken cancellationToken) =>
            (await FetchAsync("details", new object[] { id, steam }, cancellationToken).ConfigureAwait(false)).SingleOrDefault();
        public Task<IReadOnlyList<Game>> PopularAsync(CancellationToken cancellationToken) =>
            FetchAsync("popular", null, cancellationToken);
        public Task<IReadOnlyList<Game>> WeekAsync(DateOnly start, CancellationToken cancellationToken) =>
            FetchAsync("week", start, cancellationToken);
    }

    private class Source(WorkerClient worker) : RemoteProvider(worker), IDownloadSource
    {
        public IReadOnlyList<SourceInfo> Sources { get; private set; } = [];
        public override void Configure(IReadOnlyDictionary<string, string> values) =>
            Sources = Client.Call<SourceInfo[]>("configure", values);
        public Task<IReadOnlyList<SourceResult>> SearchAsync(string title, CancellationToken cancellationToken) =>
            Client.InvokeAsync<IReadOnlyList<SourceResult>>("sources", title, cancellationToken);
    }

    private sealed class Package(WorkerClient worker) : Source(worker), IPackageSource
    {
        public Task<IReadOnlyList<SourceFile>> FilesAsync(Uri mirror, CancellationToken cancellationToken) =>
            Client.InvokeAsync<IReadOnlyList<SourceFile>>("files", mirror, cancellationToken);
        public Task<Uri> ResolveAsync(Uri page, CancellationToken cancellationToken) =>
            Client.InvokeAsync<Uri>("resolve", page, cancellationToken);
    }

    private sealed class Importer(WorkerClient worker) : IListingImporter
    {
        public SourceResult ReadListing(string title, string html) => worker.Call<SourceResult>("import", new[] { title, html });
    }

    private sealed class Reader(WorkerClient worker) : IFileListReader
    {
        public Task<IReadOnlyList<SourceFile>> ReadFileListAsync(FileListRequest request, CancellationToken cancellationToken) =>
            worker.InvokeAsync<IReadOnlyList<SourceFile>>("fileList", request, cancellationToken);
    }

    private sealed class Workflow(WorkerClient worker) : ISourceWorkflow
    {
        public Task<WorkflowStep> ContinueAsync(WorkflowRequest request, CancellationToken cancellationToken) =>
            worker.InvokeAsync<WorkflowStep>("workflow", request, cancellationToken);
    }

    private sealed class GameSearch(WorkerClient worker) : IGameSourceSearch
    {
        public Task<IReadOnlyList<SourceResult>> FindAsync(GameQuery game, CancellationToken cancellationToken) =>
            worker.InvokeAsync<IReadOnlyList<SourceResult>>("find", game, cancellationToken);
    }
}
