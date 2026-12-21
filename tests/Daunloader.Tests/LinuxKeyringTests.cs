using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

public sealed class LinuxKeyringTests
{
    private sealed class Fixture : IProviderPlugin
    {
        public string Id => "org.example.fixture";
        public IReadOnlyList<PluginSetting> Settings { get; } = [
            new("name", "Name", SettingKind.Text, "Example"),
            new("token", "Token", SettingKind.Secret)
        ];
        public string? Validate(IReadOnlyDictionary<string, string> values) => null;
        public void Configure(IReadOnlyDictionary<string, string> values) { }
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("echo 'service unavailable' >&2; exit 1")]
    [InlineData("exit 2")]
    public void MissingToolOrUnavailableServiceUsesOnlySessionMemory(string? script)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TestDirectory();
        var tool = Path.Combine(temp.Paths.Root, "secret-tool");
        if (script != null)
        {
            File.WriteAllText(tool, "#!/bin/sh\n" + script + "\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        var plugin = new Fixture();
        var store = new ProviderSettings(temp.Paths) { SecretTool = tool };
        var values = store.Load(plugin);
        Assert.False(store.CanPersist(plugin.Id));
        values["name"] = "Custom";
        values["token"] = "offline-fixture";
        store.Save(plugin, values);
        Assert.Equal(values, store.Load(plugin));
        var settings = Assert.Single(Directory.GetFiles(temp.Paths.Plugins));
        Assert.DoesNotContain(values["token"], File.ReadAllText(settings), StringComparison.Ordinal);
        var next = new ProviderSettings(temp.Paths) { SecretTool = tool }.Load(plugin);
        Assert.Equal("Custom", next["name"]);
        Assert.Empty(next["token"]);
        store.Forget(plugin);
        Assert.Empty(store.Load(plugin)["token"]);
    }

    [Fact]
    public void FailedKeyringRemovalPreservesSavedFieldNamesForRetry()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TestDirectory();
        var tool = Path.Combine(temp.Paths.Root, "secret-tool");
        File.WriteAllText(tool, """
            #!/bin/sh
            case "$1" in
              lookup) exit 1 ;;
              store) [ "$#" = 4 ] && [ "$(cat)" = offline-fixture ] ;;
              clear) [ "$3" = Daunloader/org.example.fixture/token ] ;;
              *) exit 2 ;;
            esac
            """);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var plugin = new Fixture();
        var store = new ProviderSettings(temp.Paths) { SecretTool = tool };
        var values = store.Load(plugin);
        Assert.True(store.CanPersist(plugin.Id));
        values["token"] = "offline-fixture";
        store.Save(plugin, values);
        var offline = new ProviderSettings(temp.Paths) { SecretTool = tool + ".missing" };
        Assert.Throws<IOException>(() => offline.Forget(plugin));
        Assert.Throws<IOException>(() => offline.Remove(plugin.Id));
        Assert.True(File.Exists(Path.Combine(temp.Paths.Plugins, plugin.Id + ".fields.json")));
        store.Remove(plugin.Id);
        Assert.Empty(Directory.GetFiles(temp.Paths.Plugins));
    }
}
