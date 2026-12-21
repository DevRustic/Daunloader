using System.IO.Compression;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;
using Microsoft.Data.Sqlite;

namespace Daunloader.Tests;

public sealed class LocalPluginTests : IDisposable
{
    private readonly TestDirectory temp = new();
    private readonly SqliteStateStore state;
    private readonly CatalogInstaller host;
    private readonly string build;
    private string Manifest => Path.Combine(build, "manifest.json");

    public LocalPluginTests()
    {
        state = new SqliteStateStore(temp.Paths);
        host = new CatalogInstaller(null, temp.Paths, state);
        build = Directory.CreateDirectory(Path.Combine(temp.Paths.Root, "build")).FullName;
        foreach (var name in new[] { "manifest.json", "WorkflowFixture.dll" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "workflow", name), Path.Combine(build, name));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApprovalPinsExactFilesAcrossRestartUntilExplicitReload(bool folder)
    {
        var source = folder ? build : Path.Combine(temp.Paths.Root, "plugin.zip");
        if (folder) File.WriteAllText(Path.Combine(build, "other.dll"), "unrelated build output");
        else ZipFile.CreateFromDirectory(build, source);
        Assert.False(host.DeveloperMode);
        Assert.Throws<UnauthorizedAccessException>(() => host.ReviewLocal(source, folder));
        Assert.Throws<UnauthorizedAccessException>(() => host.SetDeveloperMode(true, consent: false));
        host.SetDeveloperMode(true, consent: true);
        var first = host.ReviewLocal(source, folder);
        Assert.Equal(2, first.Package.Count);
        Assert.Throws<UnauthorizedAccessException>(() => host.InstallLocal(first, null));
        Assert.Empty(state.Plugins());
        File.AppendAllText(Manifest, "\n");
        if (!folder)
        {
            File.Delete(source);
            ZipFile.CreateFromDirectory(build, source);
        }
        host.InstallLocal(first, first.Release.Sha256);
        var installed = Assert.Single(state.Plugins());
        Assert.True(installed.Enabled && installed.IsManual);
        Assert.Null(host.InstalledRelease(installed));
        var reopened = new CatalogInstaller(null, temp.Paths, new SqliteStateStore(temp.Paths));
        Assert.True(reopened.DeveloperMode);
        Assert.Equal(first.Release, reopened.ApprovedLocal(installed)!.Release);
        var changed = reopened.ReviewLocal(source, folder, installed.Id);
        Assert.NotEqual(first.Release.Sha256, changed.Release.Sha256);
        Assert.Throws<UnauthorizedAccessException>(() => reopened.InstallLocal(changed, first.Release.Sha256));
        Assert.Equal(first.Release, reopened.ApprovedLocal(installed)!.Release);
        reopened.InstallLocal(changed, changed.Release.Sha256);
        if (folder) File.WriteAllText(Manifest, "invalid");
        else File.WriteAllText(source, "invalid");
        Assert.Throws<InvalidDataException>(() => reopened.ReviewLocal(source, folder, installed.Id));
        using (var handle = reopened.OpenProvider(installed))
        {
            Assert.NotNull(handle);
            Assert.Equal(changed.Release, handle.Release);
            var provider = Assert.IsAssignableFrom<IPackageSource>(handle.Provider);
            var match = Assert.Single(await provider.SearchAsync("Orbit", TestContext.Current.CancellationToken));
            Assert.Equal("Orbit demo", match.Title);
            Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == "WorkflowFixture");
        }
        reopened.SetDeveloperMode(false, consent: false);
        Assert.False(Assert.Single(state.Plugins()).Enabled);
        Assert.Null(reopened.OpenProvider(installed));
        Assert.Throws<UnauthorizedAccessException>(() => reopened.InstallLocal(first, first.Release.Sha256));
        var disabled = new CatalogInstaller(null, temp.Paths, state);
        Assert.False(disabled.DeveloperMode);
        disabled.SetDeveloperMode(true, consent: true);
        Assert.False(Assert.Single(state.Plugins()).Enabled);
        disabled.ToggleLocal(Assert.Single(state.Plugins()));
        Assert.True(Assert.Single(state.Plugins()).Enabled);
        Assert.Equal(changed.Release, disabled.ApprovedLocal(installed)!.Release);
    }

    [Fact]
    public void CannotReplaceSignedInventoryOrReloadADifferentId()
    {
        host.SetDeveloperMode(true, consent: true);
        Assert.Throws<InvalidDataException>(() => host.ReviewLocal(build, true, "org.example.another"));
        var review = host.ReviewLocal(build, true);
        var signed = new InstalledPlugin(review.Release.Id, "0.1.0", false, false);
        state.Save(signed);
        Assert.Throws<InvalidDataException>(() => host.InstallLocal(review, review.Release.Sha256));
        Assert.Throws<InvalidDataException>(() => host.ReviewLocal(build, true));
        Assert.Equal(signed, Assert.Single(state.Plugins()));
    }

    [Theory]
    [InlineData("org.example.demo", "../bad")]
    [InlineData("WorkflowFixture.dll", "../WorkflowFixture.dll")]
    [InlineData("WorkflowFixture.dll", "C:WorkflowFixture.dll")]
    [InlineData("\"downloads\": true", "\"downloads\": true, \"domains\": [\"bad/path\"]")]
    [InlineData("\"downloads\": true", "\"downloads\": true, \"requires\": [{\"id\":\"demo.service\",\"minimum\":\"1.0.0\"}]")]
    public void InvalidBuildIsRejectedWithoutChangingInventory(string original, string replacement)
    {
        host.SetDeveloperMode(true, consent: true);
        File.WriteAllText(Manifest, File.ReadAllText(Manifest).Replace(original, replacement, StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => host.ReviewLocal(build, true));
        Assert.Empty(state.Plugins());
    }

    [Fact]
    public void LocalZipRejectsUnexpectedEntriesAndModifiedInventoryCannotStart()
    {
        host.SetDeveloperMode(true, consent: true);
        var file = Path.Combine(temp.Paths.Root, "plugin.zip");
        ZipFile.CreateFromDirectory(build, file);
        var review = host.ReviewLocal(file, false);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update)) zip.CreateEntry("../bad.dll");
        Assert.Throws<InvalidDataException>(() => host.ReviewLocal(file, false));
        host.InstallLocal(review, review.Release.Sha256);
        var installed = Assert.Single(state.Plugins());
        using var db = new SqliteConnection($"Data Source={temp.Paths.Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE local_plugins SET fingerprint='changed'";
        command.ExecuteNonQuery();
        Assert.Throws<InvalidDataException>(() => host.OpenProvider(installed));
        Assert.Throws<InvalidOperationException>(() => host.RemoveLocal(installed, new ProviderSettings(temp.Paths)));
        state.RemoveLocal(installed.Id);
        Assert.Empty(state.Plugins());
        Assert.True(File.Exists(file));
        command.CommandText = "SELECT COUNT(*) FROM local_plugins";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    public void Dispose() => temp.Dispose();
}
