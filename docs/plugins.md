# Writing a plugin

## Try the offline demo

The [Demo source](../plugins/examples/Demo/DemoSource.cs) offers a Windows or Linux build of a fictional game called Orbit. It makes no network requests. Its `example.invalid` link lets you inspect a suggestion without hosting a file.

From the repository root, use the .NET 10 SDK to build the sample and run its [offline test](../plugins/tests/Providers.Tests/DemoTests.cs).

```sh
dotnet build plugins/examples/Demo -c Release
dotnet test plugins/tests/Providers.Tests -c Release --filter FullyQualifiedName~DemoTests
```

In [developer mode](local-plugins.md), add the folder `plugins/examples/Demo/bin/Release/net10.0`. Review the package before enabling it. Open **Configure**, change **Platform** and save. The test covers both platforms, a nonmatching title, invalid settings and cancellation. It never starts a transfer.

Use [Demo.csproj](../plugins/examples/Demo/Demo.csproj) and its [manifest](../plugins/examples/Demo/manifest.json) as a starting point for `plugins/src/MyPlugin`. Rename the project, entry assembly and provider, choose a unique plugin ID and add the project to `Daunloader.slnx`. Keep the project reference to `Daunloader.PluginContracts` and the manifest's `CopyToOutputDirectory` setting so you can reload a build folder.

The older [Example collection](../plugins/examples/Example/ExampleSource.cs) exercises API 1 compatibility in the test suite. Local provider imports require API 5 or newer.

## Choose a contract

Expose one public, concrete provider with a public constructor. For web access, accept an `HttpMessageHandler` and pass it to `HttpClient`. Offline plugins can use a parameterless constructor. Implement [IProviderPlugin](../src/Daunloader.PluginContracts/Providers.cs) through the interface that fits your feature.

| Interface | What to return |
| --- | --- |
| `IGameProvider` | Suggestions, search results, details, popular games and weekly releases. Supply an ID prefix and cover URLs if available. |
| [`IGameIndexProvider`](../src/Daunloader.PluginContracts/GameIndex.cs) | Supply a paged store catalog. The host handles storage, incremental refresh, suggestions and lookup. Requires API 9 and `gameMetadata`. |
| `IDownloadSource` | Local source definitions and matching listings when a game opens. |
| `IPackageSource` | File groups for a selected mirror and a fresh transfer URL when a file starts or retries. |
| `IPluginService` | Offline operations shared by other plugins. Derive from `PluginService` for typed operations. |

## Configure settings

Declare a stable key, a label and a default for each `PluginSetting`. The host uses the key to save values. The demo declares one choice.

```csharp
private static readonly PluginSetting Platform = new("platform", "Platform", SettingKind.Choice,
    "Windows", Choices: ["Windows", "Linux"]);
```

1. Return the fields from `Settings`. Use `SettingKind.Secret` for passwords or tokens and declare `credentials` in the manifest.
2. In `Validate`, call `Platform.Accepts(value)` and check any relationships between fields. Return `null` for success or a short correction the user can act on.
3. Apply validated values in `Configure`. Leave persistence to the host. Keep credentials out of results, errors and logs.
4. Implement `TestAsync` with a small read-only check. The demo queries its local listing. Respect cancellation and provider request limits.

## Describe the package

Add `manifest.json` beside the project. Match the provider’s `Id`, assembly filename and project version exactly.

```json
{
  "id": "org.daunloader.myplugin",
  "publisher": "Example Studio",
  "version": "1.0.0",
  "description": "Find available demo downloads.",
  "help": "Open a game and select My Plugin to see its demos.",
  "changelog": [
    { "version": "1.0.0", "changes": "Added demo search." }
  ],
  "apiVersion": 8,
  "access": {
    "downloads": true,
    "domains": ["demos.example.org"]
  },
  "entryAssembly": "MyPlugin.dll",
  "dependencies": []
}
```

Use up to 180 characters for the description and 800 for help. Mention required settings, shortcuts and query examples. Put the newest version first. Its entry supplies the release notes.

For a ZIP, put `manifest.json`, the entry DLL and every managed DLL listed in `dependencies` at the root. Embed license notices for bundled code. The host supplies `Daunloader.PluginContracts.dll` and `Daunloader.Core.dll`. Leave those out of the ZIP. For an optional icon, embed `Icon.png` as `Daunloader.Icon.png` with a maximum size of 256 × 256 pixels and 16 KiB.

## Keep versions compatible

| Field | When to change it |
| --- | --- |
| `version` | Increase the three-part package version for every shipped change, including bundled DLLs. Match `<Version>` in the project and prepend a changelog entry. Keep the plugin ID stable. |
| `apiVersion` | Choose the lowest API your plugin needs. API 5 added permissions, 6 file lists, 7 workflows and game-aware search, 8 browser access and larger service messages, and 9 local game indexes. Older apps skip incompatible entries. |
| `access.requires` | Set a range for each independently installed service. Raise the minimum when a new operation becomes necessary. Keep the upper bound below incompatible versions. |

The [supported API range](../src/Daunloader.PluginContracts/IContentSource.cs) is independent of the app release number. The signed catalog offers one version per ID. Test an update with both the oldest supported service and the current one.

For a game index, provide an alphanumeric prefix, a store name and an HTTPS base URL ending in `/` on a declared domain. The host appends the numeric ID and a trailing slash. Return up to 10,000 entries per page with positive IDs and titles up to 160 characters. The initial request uses zero for both `since` and `after`. Filter changes by Unix time in seconds, advance `Next` on each page and return `null` on the final page. Each refresh allows up to 128 pages.

## Request access

Declare `downloads` for sources, `gameMetadata` for game providers and `credentials` for secret settings. List exact HTTPS domains, including artwork hosts. The app checks each GET or POST and returns the response without following redirects. Keep credentials scoped to their intended endpoint. Set `"browser": true` for plugins that call the host browser capability.

## Reuse a library

For helpers that run inside a provider, reference a library in its project and enable `CopyLocalLockFileAssemblies`. Include the managed DLLs in the package and list them in `dependencies`. A library updates with the provider and needs no catalog entry.

## Share a service

Use a separate service package when consumers need an independently installed worker. Set `"access": { "service": true }` on the service. Define operations in a contracts project beside the service implementation. Both the service and its consumers reference the contracts project and list its DLL in their own `dependencies`.

If you nest that project in a `Contracts` folder, add `<Compile Remove="Contracts/**/*.cs" />` to the service's item group so its sources compile only once. For example, this contract lets a provider check which archive formats a service supports.

```csharp
public static class Formats
{
    public static readonly ServiceOperation<string, bool> Supports = new("org.example.formats", "supports");
}
```

Register each typed operation in the service constructor. Requests and replies can be records. Each serialized message must fit in 1,048,576 characters. Keep existing operations available to older clients, using `RegisterText` for plain text protocols.

```csharp
public sealed class FormatService : PluginService
{
    public FormatService() : base(Formats.Supports.ServiceId)
    {
        Register(Formats.Supports, (extension, _) => Task.FromResult(extension is ".zip" or ".tar"));
    }
}
```

In the consumer’s `access` object, add a version range. The minimum is inclusive and the upper bound is exclusive.

```json
{
  "downloads": true,
  "requires": [
    { "id": "org.example.formats", "minimum": "1.0.0", "before": "2.0.0" }
  ]
}
```

Implement `IServiceConsumer.Connect(IPluginServices services)` and save the supplied client. Call `await Formats.Supports.CallAsync(services, ".zip", token)`. For an optional dependency, set `"optional": true` and check `services.Available(Formats.Supports.ServiceId)` first.

In the signed catalog, required services install with the consumer in one review. Compatible consumers share one worker. The host blocks circular references and removal of required services. For a local build, review and enable required services first.

## Import a saved listing

Package sources can offer `SourceAction.ImportListing` alongside the page and implement `IListingImporter`. The user selects a saved HTML file in the host. Verify the expected site, game and available options before returning a listing.

## Return download options

Give each source a stable key and label in `Sources`. Higher priorities appear first. Return the same `SourceKey` on each matching result. Use `Page` for HTTPS listings, `Magnet` for torrents and `Download` for direct files. Supply ordered `Alternatives` for a submenu.

For example, the demo returns this suggestion when its platform is Linux. The host validates the target, asks for approval and manages the transfer.

```csharp
var file = new Uri("https://example.invalid/Orbit-Linux.zip");
var result = new SourceResult("Orbit demo for Linux", file, SourceAction.Download) { SourceKey = "demo" };
```

For a shared file list, implement `IFileListReader` alongside `IPackageSource` and set `SourceOption.FileHost` to the expected file host. Keep the original list address in `Target`. In `ReadFileListAsync`, use the supplied `Links` if present. Otherwise request the page without its URL fragment. Validate the selected host and the complete set of parts before returning files. Use `FileListException` with a specific `FileListIssue` to let the user review pasted links after a failure.

For a `Files` action, return stable file pages, names and any expected SHA-256 from `FilesAsync`. Leave `OptionalGroup` null for required files. Matching group names share a checkbox. Resolve temporary URLs in `ResolveAsync`. Return the file URL directly when a host provides one. Use `PluginFailure.NoFile` when there is no link and `PluginFailure.NeedsBrowser` for a site check. Implement `IListingImporter` only if the plugin supports a user-selected HTML file.

## Build a workflow

The [offline example](../tests/WorkflowFixture/DemoSource.cs) lets the user choose a platform and review an optional guide. It runs through the real worker in [WorkerTests](../tests/Daunloader.Tests/WorkerTests.cs).

1. Implement `IGameSourceSearch` to use store IDs, game IDs or release year when available. A manual search has a title and may include a store ID, with both `ProviderId` and `GameId` null. Keep `SearchAsync` for plain titles. Both run only when the user opens a game or chooses **Search sources**.
2. Implement `ISourceWorkflow`. Return a `SourceResult` with `SourceAction.Workflow` and a stable `ActionId`, or add `SourceOption.Continue("Choose build", page, "choose")` to a menu. Use an HTTPS page and an ID of up to 80 ASCII letters, digits, dots, underscores or hyphens.
3. In `ContinueAsync`, check the action, page and submitted values. Return a `WorkflowStep` with a title, instructions, up to 32 fields and up to 20 actions. Use text, numbers, toggles and choices. Keep credentials in settings. Add a continuation to submit the form or a page link to open without leaving it.
4. Put non-sensitive context needed for the next request in `State` (8,192 characters). Workers can restart between steps. Back restores the previous form locally. A workflow can go 12 steps deep. Observe cancellation and keep each call under 30 seconds.
5. End with a message or action menu. Package sources can instead return up to 1,000 files with no fields or actions. Daunloader reviews them with the user before queuing anything.

Throw `PluginFailureException` with a [specific reason](../src/Daunloader.PluginContracts/Workflows.cs) such as `PluginFailure.RateLimited`. The app supplies the message. Keep raw responses and credentials out of errors and labels.

## Test and release

1. Add offline cases in `plugins/tests` for settings, typical responses, empty results and failures. Run the [solution checks](../README.md#development). CI also builds temporary signed packages to test installation, help and updates.
2. Local experiments and examples need no catalog entry. For approved releases, add the project and display name to the [plugin catalog](../build/plugins/catalog.json).
3. [Build.ps1](../build/plugins/Build.ps1) packages the declared DLLs. Review the ZIP, manifest, changelog and provider code together. Follow the [build and release guide](../build/README.md) for signed builds.
