// Installs verified plugins and shares dependency workers among the providers that use them.
using System.Security.Cryptography;
using Daunloader.Core;
using Daunloader.Hosting;
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

/// <summary>Verifies catalog releases. Local packages require a separate approval path.</summary>
public sealed partial class CatalogInstaller(SignedChannel? channel, UserPaths paths, IStateStore state)
{
    private SignedChannel Channel => channel ?? throw new InvalidOperationException("No signed channel.");
    private const int Limit = PluginPackage.Limit;
    public RecoveryLog? Log { get; init; }

    public void Install(PluginRelease release, bool approved)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!approved)
        {
            throw new UnauthorizedAccessException("Plugin installation requires approval.");
        }

        var prior = state.Plugins().FirstOrDefault(p => p.Id == release.Id);
        var bytes = Channel.ReadPlugin(release);
        if (prior != null && (prior.IsManual || Version.Parse(prior.Version) >= Version.Parse(release.Version)))
        {
            throw new InvalidOperationException("Cannot replace this plugin with the selected version.");
        }

        _ = Inspect(bytes, release, out _);
        if (release.Access != null && Plan([release]).Length != 1)
            throw new InvalidDataException("Install the required services first.");
        Directory.CreateDirectory(paths.Plugins);
        var temporary = Path.Combine(paths.Plugins, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, ArchivePath(release), overwrite: true);
            File.WriteAllBytes(ProofPath(release.Id, release.Version), Channel.Proof(release));
            state.Save(new InstalledPlugin(release.Id, release.Version, prior?.Enabled ?? true, false));
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public Task<IReadOnlyList<ContentItem>> ReadInstalledAsync(PluginRelease release, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Channel.Catalog().Contains(release) ||
            !state.Plugins().Contains(new InstalledPlugin(release.Id, release.Version, true, false)))
        {
            throw new InvalidOperationException("The selected version is unavailable or disabled.");
        }

        var bytes = SignedChannel.ReadLimited(ArchivePath(release), Limit);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != release.Sha256)
        {
            throw new InvalidDataException("The installed archive has changed.");
        }

        var package = Inspect(bytes, release, out _);
        var policy = new PluginPolicy(state, [package.Fingerprint]);
        return new PluginLoader(policy, state).ReadAsync(package, cancellationToken: cancellationToken);
    }

    public PluginRelease[] Plan(IReadOnlyList<PluginRelease> requested)
    {
        var rows = state.Plugins();
        var installed = rows.Select(InstalledRelease).OfType<PluginRelease>().ToArray();
        var plan = PluginGraph.Plan(installed, Channel.Catalog(), requested);
        CheckLocalConsumers(plan, rows);
        foreach (var item in plan)
        {
            if (rows.Any(p => p.Id == item.Id && (p.IsManual || Version.Parse(p.Version) >= Version.Parse(item.Version))))
                throw new InvalidDataException($"Cannot replace {item.DisplayName}.");
        }
        return plan;
    }

    public void Remove(InstalledPlugin plugin, ProviderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(settings);
        var rows = state.Plugins();
        if (!rows.Contains(plugin) || plugin.IsManual) throw new InvalidOperationException();
        if (rows.Where(p => p.Id != plugin.Id && (!p.IsManual || p.Enabled)).Select(DependencyRelease).OfType<PluginRelease>()
            .Any(p => PluginGraph.Needs(p, plugin.Id)))
            throw new InvalidOperationException("Another plugin requires this dependency.");
        var release = InstalledRelease(plugin);
        settings.Remove(plugin.Id);
        if (release != null)
        {
            File.Delete(ArchivePath(release));
            File.Delete(Path.Combine(paths.Cache, release.FileName));
        }
        File.Delete(ProofPath(plugin.Id, plugin.Version));
        state.RemovePlugin(plugin.Id);
    }

    private string ProofPath(string id, string version) => Path.Combine(paths.Plugins,
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id + ":" + version))) + ".receipt");

    public PluginRelease? InstalledRelease(InstalledPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (plugin.IsManual || channel == null) return null;
        var path = ProofPath(plugin.Id, plugin.Version);
        if (!File.Exists(path)) return null;
        return channel.VerifyProof(SignedChannel.ReadLimited(path, 512 << 10), plugin.Id, plugin.Version);
    }

    private readonly Dictionary<string, (WorkerClient Client, int Users)> shared = [];

    internal int SharedCount => shared.Count;

    public ProviderHandle? OpenProvider(InstalledPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        var installed = state.Plugins();
        var snapshots = new Dictionary<string, LocalPluginReview>();
        if (!plugin.Enabled || !installed.Contains(plugin) || Find(plugin) is not { } release
            || release.Access is not { Service: false }) return null;
        var leases = new List<string>();
        WorkerClient? client = null;
        try
        {
            client = Start(release, new HashSet<string>());
            return new ProviderHandle(RemoteProvider.Create(client), release, Close);
        }
        catch { Close(); throw; }

        PluginRelease? Find(InstalledPlugin row)
        {
            if (!row.IsManual) return InstalledRelease(row);
            if (!snapshots.TryGetValue(row.Id, out var package))
            {
                package = ApprovedLocal(row);
                if (package == null) return null;
                snapshots.Add(row.Id, package);
            }
            return package.Release;
        }

        WorkerClient Start(PluginRelease current, HashSet<string> stack)
        {
            if (!stack.Add(current.Id)) throw new InvalidDataException("Circular dependency.");
            var local = snapshots.TryGetValue(current.Id, out var snapshot);
            var services = new Dictionary<string, WorkerClient>();
            foreach (var need in current.Access?.Requires ?? [])
            {
                // A local service may only ever receive calls from another local package.
                var row = installed.SingleOrDefault(p => p.Id == need.Id && p.Enabled && (local || !p.IsManual));
                if (row == null || !need.Accepts(row.Version) || Find(row) is not { Access.Service: true } service)
                {
                    if (need.Optional) continue;
                    throw new InvalidDataException("Missing service.");
                }
                var key = service.Sha256;
                var child = Start(service, stack);
                var lease = shared.GetValueOrDefault(key, (Client: child, Users: 0));
                shared[key] = (lease.Client, lease.Users + 1);
                leases.Add(key);
                services.Add(service.Id, lease.Client);
            }
            stack.Remove(current.Id);
            if (shared.TryGetValue(current.Sha256, out var active)) return active.Client;
            PluginPackage package;
            PluginLoader.Manifest manifest;
            if (snapshot != null)
            {
                package = snapshot.Package;
                manifest = snapshot.Manifest;
            }
            else
            {
                var bytes = SignedChannel.ReadLimited(ArchivePath(current), Limit);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != current.Sha256) throw new InvalidDataException("Plugin changed.");
                package = Inspect(bytes, current, out manifest);
            }
            return new WorkerClient(new(current.Id, manifest.EntryAssembly, package.Snapshot(), [.. services.Keys]),
                current.Access, services, current.ApiVersion, Log);
        }

        void Close()
        {
            client?.Dispose();
            foreach (var key in leases.AsEnumerable().Reverse())
            {
                var lease = shared[key];
                if (lease.Users > 1) shared[key] = (lease.Client, lease.Users - 1);
                else { shared.Remove(key); lease.Client.Dispose(); }
            }
        }
    }

    private string ArchivePath(PluginRelease release) => Path.Combine(paths.Plugins, release.Sha256 + ".zip");

    private static PluginPackage Inspect(byte[] bytes, PluginRelease release, out PluginLoader.Manifest manifest)
    {
        var package = PluginPackage.FromArchive(bytes);
        manifest = PluginLoader.Validate(package);
        if (manifest.Id != release.Id || manifest.Publisher != release.Publisher || manifest.Version != release.Version ||
            manifest.ApiVersion != release.ApiVersion || manifest.Access != release.Access)
        {
            throw new InvalidDataException("The plugin does not match the catalog.");
        }

        return package;
    }
}
