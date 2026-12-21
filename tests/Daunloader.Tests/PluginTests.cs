using System.Text;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class PluginTests
{
    private static Dictionary<string, byte[]> Fixture() =>
        new()
        {
            ["manifest.json"] = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixture", "manifest.json")),
            ["Example.dll"] = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixture", "Example.dll"))
        };

    [Fact]
    public async Task ApprovedSnapshotUsesSharedContractAndRespectsDisabledState()
    {
        using var temp = new TestDirectory();
        var files = Fixture();
        var package = new PluginPackage(files);
        var state = new SqliteStateStore(temp.Paths);
        var loader = new PluginLoader(new PluginPolicy(state, [package.Fingerprint]), state);
        files["Example.dll"][0] ^= 1;

        var result = await loader.ReadAsync(package, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("fixture-1", Assert.Single(result).Id);
        var installed = Assert.Single(state.Plugins());
        Assert.False(installed.IsManual);
        state.Save(installed with { Enabled = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            loader.ReadAsync(package, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeveloperModeRequiresConsentAndPackageSpecificConfirmation()
    {
        using var temp = new TestDirectory();
        var package = new PluginPackage(Fixture());
        var state = new SqliteStateStore(temp.Paths);
        var policy = new PluginPolicy(state, []);
        var loader = new PluginLoader(policy, state);
        var token = TestContext.Current.CancellationToken;
        Assert.False(policy.DeveloperMode);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => loader.ReadAsync(package, package.Fingerprint, token));
        Assert.Throws<UnauthorizedAccessException>(() => policy.SetDeveloperMode(true, consent: false));
        policy.SetDeveloperMode(true, consent: true);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => loader.ReadAsync(package, "another", token));
        Assert.Empty(state.Plugins());
        Assert.Single(await loader.ReadAsync(package, package.Fingerprint, token));
        Assert.True(Assert.Single(state.Plugins()).Enabled);
        policy.SetDeveloperMode(false, consent: false);
        Assert.False(Assert.Single(state.Plugins()).Enabled);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => loader.ReadAsync(package, package.Fingerprint, token));
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("Example.dll")]
    public async Task ChangedPackageLosesReviewStatus(string name)
    {
        using var temp = new TestDirectory();
        var files = Fixture();
        var state = new SqliteStateStore(temp.Paths);
        var policy = new PluginPolicy(state, [new PluginPackage(files).Fingerprint]);
        files[name][0] ^= 1;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new PluginLoader(policy, state).ReadAsync(new PluginPackage(files), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(state.Plugins());
    }

    [Theory]
    [InlineData("bad-json")]
    [InlineData("api")]
    [InlineData("version")]
    [InlineData("path")]
    [InlineData("bad-dll")]
    [InlineData("undeclared")]
    [InlineData("missing")]
    [InlineData("self-trust")]
    public async Task InvalidPackagesAreRejectedBeforeAssemblyLoad(string problem)
    {
        using var temp = new TestDirectory();
        var files = Fixture();
        var manifest = Encoding.UTF8.GetString(files["manifest.json"]);
        files["manifest.json"] = Encoding.UTF8.GetBytes(problem switch
        {
            "bad-json" => "{",
            "api" => manifest.Replace("\"apiVersion\": 1", "\"apiVersion\": 99", StringComparison.Ordinal),
            "version" => manifest.Replace("1.0.0", "2.0.0", StringComparison.Ordinal),
            "path" => manifest.Replace("Example.dll", "../Example.dll", StringComparison.Ordinal),
            "self-trust" => manifest.Replace("{", "{\"approved\":true,", StringComparison.Ordinal),
            _ => manifest
        });
        switch (problem)
        {
            case "bad-dll":
                files["Example.dll"] = [1, 2];
                break;
            case "undeclared":
                files.Add("extra.dll", [1]);
                break;
            case "missing":
                files.Remove("Example.dll");
                break;
        }

        var package = new PluginPackage(files);
        var state = new SqliteStateStore(temp.Paths);
        var loader = new PluginLoader(new PluginPolicy(state, [package.Fingerprint]), state);
        var loaded = false;
        void Observe(object? sender, AssemblyLoadEventArgs args)
        {
            if (args.LoadedAssembly.GetName().Name == "Example")
            {
                loaded = true;
            }
        }

        AppDomain.CurrentDomain.AssemblyLoad += Observe;
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                loader.ReadAsync(package, cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyLoad -= Observe;
        }

        Assert.False(loaded);
        Assert.Empty(state.Plugins());
    }
}
