using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class CatalogIsolation;

[Collection<CatalogIsolation>]
public sealed class CatalogTests : IDisposable
{
    private readonly TestDirectory temp = new();
    private readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly SqliteStateStore state;
    private readonly SignedChannel channel;
    private readonly CatalogInstaller installer;

    public CatalogTests()
    {
        state = new SqliteStateStore(temp.Paths);
        channel = new SignedChannel(temp.Paths.Root, signer.ExportSubjectPublicKeyInfo());
        installer = new CatalogInstaller(channel, temp.Paths, state);
    }

    [Fact]
    public async Task ApprovedZipLoadsFromVerifiedLocalCopyAndRechecksIntegrity()
    {
        var release = CreateRelease();
        Assert.Equal(release, Assert.Single(channel.Catalog()));
        Assert.Throws<UnauthorizedAccessException>(() => installer.Install(release, false));
        Assert.Empty(state.Plugins());
        Assert.False(Directory.Exists(temp.Paths.Plugins));
        installer.Install(release, true);
        File.Delete(Path.Combine(temp.Paths.Root, release.FileName));
        var items = await installer.ReadInstalledAsync(release, TestContext.Current.CancellationToken);
        Assert.Equal("fixture-1", Assert.Single(items).Id);
        var archive = Assert.Single(Directory.GetFiles(temp.Paths.Plugins, "*.zip"));
        Assert.Single(Directory.GetFiles(temp.Paths.Plugins, "*.receipt"));
        File.AppendAllText(archive, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.ReadInstalledAsync(release, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("traversal")]
    [InlineData("mismatch")]
    [InlineData("catalog")]
    [InlineData("archive")]
    [InlineData("downgrade")]
    [InlineData("unsupported")]
    public void FailedReplacementRetainsInventory(string problem)
    {
        var previous = new InstalledPlugin("org.daunloader.example", problem == "downgrade" ? "2.0.0" : "0.9.0", false, false);
        state.Save(previous);
        var release = CreateRelease(problem);
        if (problem == "catalog")
        {
            File.AppendAllText(Path.Combine(temp.Paths.Root, "plugins.json"), " ");
        }
        else if (problem == "archive")
        {
            File.AppendAllText(Path.Combine(temp.Paths.Root, release.FileName), " ");
        }

        if (problem == "downgrade")
        {
            Assert.Throws<InvalidOperationException>(() => installer.Install(release, true));
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => installer.Install(release, true));
        }

        Assert.Equal(previous, Assert.Single(state.Plugins()));
        Assert.False(Directory.Exists(temp.Paths.Plugins));
    }

    [Fact]
    public void UntrustedReceiptDoesNotBlockIndependentInstallOrGrantAccess()
    {
        var release = CreateRelease();
        installer.Install(release, true);
        var installed = Assert.Single(state.Plugins());
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var feed = new SignedChannel(temp.Paths.Root, other.ExportSubjectPublicKeyInfo());
        var second = new CatalogInstaller(feed, temp.Paths, state);
        var bytes = File.ReadAllBytes(Path.Combine(temp.Paths.Root, "plugins.json"));
        File.WriteAllBytes(Path.Combine(temp.Paths.Root, "plugins.json.sig"), other.SignData(bytes, HashAlgorithmName.SHA256));
        Assert.Contains("another channel", second.CheckInstallation(installed).Problem);
        Assert.Null(second.CheckInstallation(installed).Release);
        Assert.Throws<InvalidDataException>(() => second.OpenProvider(installed));
        var name = Assert.Single(Directory.GetFiles(temp.Paths.Plugins, "*.receipt"));
        var unrelated = new InstalledPlugin("org.example.unrelated", "1.0.0", true, false);
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(unrelated.Id + ":" + unrelated.Version)));
        File.Move(name, Path.Combine(temp.Paths.Plugins, key + ".receipt"));
        state.RemovePlugin(installed.Id);
        state.Save(unrelated);
        Assert.Equal(release, Assert.Single(second.Plan([release])));
        second.Install(release, true);
        Assert.Equal(release, second.InstalledRelease(installed));
        Assert.Null(second.CheckInstallation(unrelated).Release);
    }

    [Theory]
    [InlineData("receipt", "receipt is missing")]
    [InlineData("corrupt", "verify the receipt")]
    [InlineData("package", "package is missing")]
    [InlineData("modified", "checksum")]
    public void RepairRechecksSignedPackageAndPreservesDisabledState(string damage, string message)
    {
        var release = CreateRelease();
        installer.Install(release, true);
        var installed = Assert.Single(state.Plugins()) with { Enabled = false };
        state.Save(installed);
        var name = Assert.Single(Directory.GetFiles(temp.Paths.Plugins, "*.receipt"));
        var archive = Assert.Single(Directory.GetFiles(temp.Paths.Plugins, "*.zip"));
        switch (damage)
        {
            case "receipt": File.Delete(name); break;
            case "corrupt": File.WriteAllText(name, "{"); break;
            case "package": File.Delete(archive); break;
            case "modified": File.AppendAllText(archive, "modified"); break;
        }
        Assert.Contains(message, installer.CheckInstallation(installed).Problem);
        Assert.Throws<InvalidDataException>(() => installer.Plan([release]));
        Assert.Equal(release, Assert.Single(installer.Plan([release], repair: true)));
        Assert.Throws<UnauthorizedAccessException>(() => installer.Install(release, false, repair: true));
        installer.Install(release, true, repair: true);
        Assert.Null(installer.CheckInstallation(installed).Problem);
        Assert.Equal(installed, Assert.Single(state.Plugins()));
        Assert.Throws<InvalidOperationException>(() => installer.Install(release, true, repair: true));
    }

    [Fact]
    public void DamagedDependencyIsPulledIntoConsumerUpdatePlan()
    {
        var original = CreateRelease();
        var serviceBytes = File.ReadAllBytes(Path.Combine(temp.Paths.Root, original.FileName));
        var service = original with { Id = "example.service", ApiVersion = 5, Access = new PluginAccess { Service = true } };
        var consumer = service with
        {
            Id = "example.consumer",
            Access = new PluginAccess { Downloads = true, Requires = [new ServiceDependency(service.Id, "1.0.0")] },
            Sha256 = Convert.ToHexString(SHA256.HashData([.. serviceBytes, 1]))
        };
        var nextConsumer = consumer with { Version = "1.1.0" };
        var index = Path.Combine(temp.Paths.Root, "plugins.json");
        void Sign(params PluginRelease[] releases)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(releases, JsonSerializerOptions.Web);
            File.WriteAllBytes(index, bytes);
            File.WriteAllBytes(index + ".sig", signer.SignData(bytes, HashAlgorithmName.SHA256));
        }
        Sign(service, consumer);
        Directory.CreateDirectory(temp.Paths.Plugins);
        foreach (var release in new[] { service, consumer })
        {
            var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(release.Id + ":" + release.Version)));
            File.WriteAllBytes(Path.Combine(temp.Paths.Plugins, key + ".receipt"), channel.Proof(release));
        }
        Sign(service, nextConsumer);
        File.WriteAllBytes(Path.Combine(temp.Paths.Plugins, service.Sha256 + ".zip"), serviceBytes);
        File.WriteAllBytes(Path.Combine(temp.Paths.Plugins, consumer.Sha256 + ".zip"), [.. serviceBytes, 1]);
        state.Save(new InstalledPlugin(service.Id, service.Version, true, false));
        state.Save(new InstalledPlugin(consumer.Id, consumer.Version, true, false));
        Assert.Equal(2, installer.VerifiedInventory(state.Plugins()).Length);
        File.Delete(Path.Combine(temp.Paths.Plugins, service.Sha256 + ".zip"));
        Assert.Contains("package is missing", installer.CheckInstallation(state.Plugins().Single(p => p.Id == service.Id)).Problem);
        Assert.Empty(installer.VerifiedInventory(state.Plugins()));
        Assert.Equal([service, nextConsumer], installer.Plan([nextConsumer]));
    }

    [Fact]
    public void FuturePluginsDoNotBlockSupportedUpdatesOrInvalidateReceipts()
    {
        var supported = CreateRelease();
        var index = Path.Combine(temp.Paths.Root, "plugins.json");
        var row = JsonSerializer.Serialize(supported, JsonSerializerOptions.Web);
        const string future = """{"id":"org.example.future","apiVersion":999,"newFeature":{"kind":"unknown"}}""";
        Sign(future);
        Assert.Equal(supported, Assert.Single(channel.Catalog(out var skipped)));
        Assert.Equal(1, skipped);
        var unknown = supported with { Id = "org.example.future", ApiVersion = 999 };
        Assert.Throws<InvalidDataException>(() => installer.Install(unknown, true));
        installer.Install(supported, true);
        File.AppendAllText(index, " ");
        Assert.Throws<InvalidDataException>(() => channel.Catalog());
        Assert.Equal(supported, installer.InstalledRelease(Assert.Single(state.Plugins())));

        foreach (var invalid in new[]
        {
            """{"id":"org.daunloader.example","apiVersion":999}""",
            """{"id":"org.example.future","apiVersion":0}""",
            """{"id":"org.example.future","apiVersion":3,"apiVersion":999}""",
            """{"id":"org.example.future","apiVersion":999,"id":"org.example.other"}""",
            """{"id":"org.example.future","apiVersion":1,"newFeature":true}"""
        })
        {
            Sign(invalid);
            Assert.Throws<InvalidDataException>(() => channel.Catalog());
        }

        void Sign(string entry)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"[{entry},{row}]");
            File.WriteAllBytes(index, bytes);
            File.WriteAllBytes(index + ".sig", signer.SignData(bytes, HashAlgorithmName.SHA256));
        }
    }

    [Fact]
    public void AutomaticUpdatesRequireTheSamePublisherAndNoNewAccess()
    {
        var access = new PluginAccess
        {
            Domains = ["files.example.org", "images.example.org"],
            Downloads = true,
            Requires = [new ServiceDependency("org.example.optional", "1.0.0", Optional: true)]
        };
        var current = CreateRelease() with { Access = access, ApiVersion = 5 };
        var next = current with { Version = "1.1.0" };
        Assert.True(PluginGraph.CanAutoUpdate(current, next));
        Assert.True(PluginGraph.CanAutoUpdate(current, next with
        {
            Access = access with { Downloads = false, Domains = ["files.example.org"], Requires = [] }
        }));
        Assert.False(PluginGraph.CanAutoUpdate(null, next));
        Assert.False(PluginGraph.CanAutoUpdate(current, current));
        Assert.False(PluginGraph.CanAutoUpdate(current, next with { Id = "other.package" }));
        Assert.False(PluginGraph.CanAutoUpdate(current, next with { Publisher = "Other publisher" }));
        Assert.False(PluginGraph.CanAutoUpdate(current with { Access = null }, next));
        Assert.False(PluginGraph.CanAutoUpdate(current, next with { Access = null }));
        PluginAccess[] changes =
        [
            access with { Service = true },
            access with { Credentials = true },
            access with { GameMetadata = true },
            access with { Domains = ["other.example.org"] },
            access with { Requires = [new ServiceDependency("org.example.new", "1.0.0")] },
            access with { Requires = [access.Requires[0] with { Optional = false }] }
        ];
        Assert.All(changes, change => Assert.False(PluginGraph.CanAutoUpdate(current, next with { Access = change })));
    }

    [Fact]
    public void AutomaticPlansExcludeNewDependenciesAndKeepIndependentUpgrades()
    {
        var service = CreateRelease() with { Id = "example.service", ApiVersion = 5, Access = new PluginAccess { Service = true } };
        var consumer = service with
        {
            Id = "example.consumer",
            Access = new PluginAccess { Downloads = true, Requires = [new ServiceDependency(service.Id, "1.0.0")] }
        };
        var independent = service with { Id = "example.independent", Access = new PluginAccess { GameMetadata = true } };
        var nextConsumer = consumer with
        {
            Version = "1.1.0",
            Access = consumer.Access! with { Requires = [new ServiceDependency(service.Id, "1.1.0")] }
        };
        var nextIndependent = independent with { Version = "1.1.0" };
        var nextService = service with { Version = "1.1.0" };
        var standalone = consumer with { Access = new PluginAccess { Downloads = true } };
        Assert.Equal([nextIndependent], PluginGraph.PlanAutomatic([standalone, independent], [nextService, nextConsumer, nextIndependent]));
        Assert.Equal([nextIndependent], PluginGraph.PlanAutomatic([consumer, service, independent],
            [nextService with { Publisher = "Other" }, nextConsumer, nextIndependent]));
        Assert.Equal([nextService, nextConsumer, nextIndependent], PluginGraph.PlanAutomatic([consumer, service, independent],
            [nextService, nextConsumer, nextIndependent]));
    }

    [Fact]
    public void UpdatesPreserveDisabledStateAndRejectWrongTrustRoot()
    {
        var release = CreateRelease();
        using var different = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var other = new SignedChannel(temp.Paths.Root, different.ExportSubjectPublicKeyInfo());
        Assert.Throws<InvalidDataException>(() => other.Catalog());
        state.Save(new InstalledPlugin(release.Id, "0.9.0", false, false));
        installer.Install(release, true);
        Assert.Equal(new InstalledPlugin(release.Id, "1.0.0", false, false), Assert.Single(state.Plugins()));
    }

    [Fact]
    public async Task OnlyApprovedSignedProviderLoadsEvenWhenFeedGoesOffline()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "igdb");
        using var info = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixture, "manifest.json")));
        var release = new PluginRelease("org.daunloader.igdb", "Daunloader",
            info.RootElement.GetProperty("version").GetString()!, info.RootElement.GetProperty("apiVersion").GetInt32(),
            "Daunloader plugins", "Test", "", "IGDB",
            Access: info.RootElement.GetProperty("access").Deserialize<Daunloader.PluginContracts.PluginAccess>(JsonSerializerOptions.Web));
        var file = Path.Combine(temp.Paths.Root, release.FileName);
        ZipFile.CreateFromDirectory(fixture, file);
        release = release with { Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { release }, JsonSerializerOptions.Web);
        var index = Path.Combine(temp.Paths.Root, "plugins.json");
        File.WriteAllBytes(index, bytes);
        File.WriteAllBytes(index + ".sig", signer.SignData(bytes, HashAlgorithmName.SHA256));
        var handler = new ProviderHandler(temp.Paths.Root);
        using var client = new HttpClient(handler);
        var key = signer.ExportSubjectPublicKeyInfo();
        var feed = new SignedChannel(temp.Paths.Cache, key, new GitHubAppChannel(client, "https://github.com/example/fixture", key));
        var host = new CatalogInstaller(feed, temp.Paths, state);
        var token = TestContext.Current.CancellationToken;
        await feed.RefreshAsync(token);
        Assert.Equal(release, Assert.Single(feed.Catalog()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => feed.FetchAsync(release, false, token));
        Assert.Equal(0, handler.Packages);
        await feed.FetchAsync(release, true, token);
        host.Install(release, true);
        Assert.Equal(1, handler.Packages);
        File.Delete(index);
        var plugin = Assert.Single(state.Plugins());
        using var handle = installer.OpenProvider(plugin);
        var provider = Assert.IsAssignableFrom<Daunloader.PluginContracts.IGameProvider>(handle!.Provider);
        Assert.NotNull(provider.Validate(new Dictionary<string, string>()));
        var archive = Assert.Single(Directory.GetFiles(temp.Paths.Plugins, "*.zip"));
        File.AppendAllText(archive, "changed");
        Assert.Throws<InvalidDataException>(() => installer.OpenProvider(plugin));
        state.Save(plugin with { Enabled = false });
        Assert.Null(installer.OpenProvider(plugin));
    }

    private sealed class ProviderHandler(string directory) : HttpMessageHandler
    {
        public int Packages { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.github.com")
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"tag_name":"plugins-v2.0.0","draft":false,"prerelease":false},{"tag_name":"app-v8.0.0","draft":false,"prerelease":false},{"tag_name":"plugins-v7.0.0","draft":false,"prerelease":true}]""")
                });
            }
            Assert.StartsWith("https://github.com/example/fixture/releases/download/plugins-v2.0.0/", uri.AbsoluteUri, StringComparison.Ordinal);
            if (uri.AbsolutePath.EndsWith(".zip", StringComparison.Ordinal)) Packages++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(directory, uri.Segments[^1])))
            });
        }
    }

    private PluginRelease CreateRelease(string? problem = null)
    {
        var release = new PluginRelease("org.daunloader.example", problem == "mismatch" ? "Other" : "Daunloader contributors",
            "1.0.0", problem == "unsupported" ? 100 : 1, "plugins/examples/Example", "Local test", "");
        var file = Path.Combine(temp.Paths.Root, release.FileName);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "fixture");
            zip.CreateEntryFromFile(Path.Combine(fixture, "manifest.json"), "manifest.json");
            zip.CreateEntryFromFile(Path.Combine(fixture, "Example.dll"), "Example.dll");
            if (problem == "duplicate" || problem == "traversal")
            {
                zip.CreateEntry(problem == "duplicate" ? "EXAMPLE.DLL" : "../other.dll");
            }
        }

        release = release with { Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) };
        var index = Path.Combine(temp.Paths.Root, "plugins.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { release }, JsonSerializerOptions.Web);
        File.WriteAllBytes(index, bytes);
        File.WriteAllBytes(index + ".sig", signer.SignData(bytes, HashAlgorithmName.SHA256));
        return release;
    }

    public void Dispose()
    {
        signer.Dispose();
        temp.Dispose();
    }
}
