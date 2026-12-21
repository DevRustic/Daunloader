// Checks a plugin’s manifest and assemblies before running it in a worker.
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Daunloader.Core;
using Daunloader.Hosting;
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

/// <summary>Runs one explicitly requested source. Never discovers or auto-starts DLLs.</summary>
public sealed class PluginLoader(PluginPolicy policy, IStateStore state)
{
    private static readonly Assembly Contract = typeof(IContentSource).Assembly;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public async Task<IReadOnlyList<ContentItem>> ReadAsync(PluginPackage package,
        string? confirmedFingerprint = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        cancellationToken.ThrowIfCancellationRequested();
        policy.RequirePermission(package.Fingerprint, confirmedFingerprint);
        var manifest = Validate(package);
        var manual = !policy.IsApproved(package.Fingerprint);
        var installed = state.Plugins().FirstOrDefault(p => p.Id == manifest.Id);
        if (installed != null && (!installed.Enabled || installed.IsManual != manual || installed.Version != manifest.Version))
        {
            throw new InvalidOperationException("The installed source is disabled or does not match the package.");
        }

        using var worker = new WorkerClient(new(manifest.Id, manifest.EntryAssembly, package.Snapshot(), []), null,
            new Dictionary<string, WorkerClient>());
        if (worker.Info.Kind != "collection") throw new InvalidDataException("Expected a content collection.");
        var items = await worker.InvokeAsync<ContentItem[]>("collection", null, cancellationToken).ConfigureAwait(false);
        state.Save(new InstalledPlugin(manifest.Id, manifest.Version, true, manual));
        return items;
    }

    internal static Manifest ReadManifest(Stream stream)
    {
        Manifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<Manifest>(stream, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed manifest.", ex);
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id) ||
            string.IsNullOrWhiteSpace(manifest.Publisher) ||
            !Version.TryParse(manifest.Version, out var version) || version.Build < 0 ||
            !PluginApi.Supports(manifest.ApiVersion) || manifest.Dependencies is not { Length: <= 30 })
        {
            throw new InvalidDataException("Incomplete or incompatible manifest.");
        }

        if ((manifest.ApiVersion >= 5) != (manifest.Access != null)) throw new InvalidDataException("Missing permission declaration.");
        SignedChannel.CheckAccess(manifest.Access);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Contract.GetName().Name + ".dll" };
        foreach (var file in manifest.Dependencies.Prepend(manifest.EntryAssembly))
        {
            if (string.IsNullOrWhiteSpace(file) || file.Length > 128 || !file.EndsWith(".dll", StringComparison.Ordinal) ||
                file.Contains('/') || file.Contains('\\') || file.Contains(':') || !names.Add(file))
            {
                throw new InvalidDataException("Invalid or duplicate assembly name.");
            }
        }
        return manifest;
    }

    internal static Manifest Validate(PluginPackage package)
    {
        using var stream = package.Open("manifest.json");
        var manifest = ReadManifest(stream);
        if (package.Count != manifest.Dependencies.Length + 2)
            throw new InvalidDataException("Unexpected package file count.");
        foreach (var file in manifest.Dependencies.Prepend(manifest.EntryAssembly))
        {
            using var bytes = package.Open(file);
            try
            {
                using var pe = new PEReader(bytes);
                if (!pe.HasMetadata)
                {
                    throw new InvalidDataException("A managed assembly is required.");
                }

                var metadata = pe.GetMetadataReader();
                var definition = metadata.GetAssemblyDefinition();
                if (metadata.GetString(definition.Name) + ".dll" != file ||
                    (file == manifest.EntryAssembly && definition.Version.ToString(3) != manifest.Version))
                {
                    throw new InvalidDataException("The assembly name or version differs from the manifest.");
                }

                var references = metadata.AssemblyReferences.Select(metadata.GetAssemblyReference)
                    .Where(r => metadata.GetString(r.Name) == Contract.GetName().Name).ToArray();
                if (references.Any(r => r.Version != Contract.GetName().Version) ||
                    (file == manifest.EntryAssembly && references.Length != 1))
                {
                    throw new InvalidDataException("Incompatible plugin contract.");
                }
            }
            catch (BadImageFormatException ex)
            {
                throw new InvalidDataException("Invalid assembly.", ex);
            }
        }

        return manifest;
    }

    internal sealed record Manifest(string Id, string Publisher, string Version, int ApiVersion,
        string EntryAssembly, string[] Dependencies, string? Description = null, string? Help = null,
        Change[]? Changelog = null, PluginAccess? Access = null);

    internal sealed record Change(string Version, string Changes);
}
