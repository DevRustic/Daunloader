// Lets the user pick a demo build and an optional guide without contacting a server.
using Daunloader.PluginContracts;

namespace WorkflowFixture;

public sealed class DemoSource : IPackageSource, IGameSourceSearch, ISourceWorkflow
{
    private static readonly Uri Listing = new("https://example.invalid/orbit/");
    public string Id => "org.example.demo";
    public IReadOnlyList<PluginSetting> Settings => [];
    public string? Validate(IReadOnlyDictionary<string, string> values) => null;
    public void Configure(IReadOnlyDictionary<string, string> values) { }
    public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<SourceResult>> FindAsync(GameQuery game, CancellationToken cancellationToken) =>
        SearchAsync(game.Stores.Contains(new StoreIdentity("Example Store", "42")) ? "Orbit" : game.Title, cancellationToken);

    public Task<IReadOnlyList<SourceResult>> SearchAsync(string title, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new SourceResult("Orbit demo", Listing, SourceAction.Workflow) { ActionId = "choose" };
        return Task.FromResult<IReadOnlyList<SourceResult>>(title.Equals("Orbit", StringComparison.OrdinalIgnoreCase) ? [result] : []);
    }

    public async Task<WorkflowStep> ContinueAsync(WorkflowRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Page != Listing) throw new PluginFailureException(PluginFailure.NotFound);
        if (request.Action == "choose")
            return new()
            {
                Title = "Choose your build",
                State = "demo-v1",
                Fields = [new("platform", "Platform", SettingKind.Choice, "Windows", Choices: ["Windows", "Linux"])],
                Actions = [SourceOption.Continue("Review files", Listing, "review")]
            };

        // A new worker can resume this step from the request alone.
        var platform = request.Values?.GetValueOrDefault("platform");
        if (request.Action != "review" || request.State != "demo-v1" || platform is not ("Windows" or "Linux"))
            throw new PluginFailureException(PluginFailure.InvalidResponse);
        var files = await FilesAsync(new Uri(Listing, platform), cancellationToken).ConfigureAwait(false);
        return new() { Title = "Orbit demo", Files = files };
    }

    public Task<IReadOnlyList<SourceFile>> FilesAsync(Uri mirror, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mirror != new Uri(Listing, "Windows") && mirror != new Uri(Listing, "Linux"))
            throw new PluginFailureException(PluginFailure.NoFile);
        var name = $"Orbit-{mirror.Segments[^1]}.zip";
        return Task.FromResult<IReadOnlyList<SourceFile>>([
            new(name, new Uri(Listing, name)),
            new("Guide.pdf", new Uri(Listing, "Guide.pdf"), "Guide")
        ]);
    }

    public Task<Uri> ResolveAsync(Uri page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Listing.IsBaseOf(page)) throw new PluginFailureException(PluginFailure.NoFile);
        return Task.FromResult(page);
    }
}
