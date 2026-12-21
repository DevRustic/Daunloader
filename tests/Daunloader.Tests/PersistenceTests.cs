using Daunloader.Core;
using Daunloader.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Daunloader.Tests;

public sealed class PersistenceTests
{
    [Fact]
    public void PreferencesAreLocalAndSurviveReplacement()
    {
        using var temp = new TestDirectory();
        var store = new JsonPreferences(temp.Paths);
        Assert.Equal(new Preferences(), store.Read());
        var chosen = new Preferences(BaseTheme.Light, Accent.SteelBlue, false);
        store.Save(new Preferences());
        store.Save(chosen);
        Assert.Equal(chosen, new JsonPreferences(temp.Paths).Read());
        Assert.Single(Directory.GetFiles(temp.Paths.Root));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{\"Accent\": 999}")]
    [InlineData("{\"AutoInstall\": \"Plugins\"}")]
    [InlineData("{\"AutoInstall\": 2}")]
    [InlineData("{\"SourceLimit\": 0}")]
    [InlineData("{\"SourceLimit\": 21}")]
    [InlineData("{\"SourceOrder\": [\"invalid\"]}")]
    [InlineData("{\"Theme\": \"invalid\"}")]
    public void InvalidPreferencesAreReportedAndPreserved(string json)
    {
        using var temp = new TestDirectory();
        File.WriteAllText(temp.Paths.Preferences, json);
        Assert.Throws<InvalidDataException>(() => new JsonPreferences(temp.Paths).Read());
        Assert.Equal(json, File.ReadAllText(temp.Paths.Preferences));
    }

    [Fact]
    public void RestartPreservesFileProgressAndOnlyPausesActiveJobs()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var job = new DownloadJob("1", "pkg", "games/it's a demo", JobState.Active, 1, 8);
        var queued = job with { Id = "2", FilePath = "part-2", State = JobState.Queued, BytesReceived = 0 };
        store.Save(job);
        store.Save(queued);
        store.Save(job with { BytesReceived = 3 });
        store.PauseActiveJobs();
        var jobs = new SqliteStateStore(temp.Paths).Jobs();
        Assert.Equal(job with { BytesReceived = 3, State = JobState.Paused }, jobs[0]);
        Assert.Equal(37.5, jobs[0].Progress);
        Assert.Equal(queued, jobs[1]);
        Assert.Equal(2, jobs.Count);
    }

    [Fact]
    public void InvalidProgressDoesNotReplaceLastValidState()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var job = new DownloadJob("file", "pkg", "demo", JobState.Queued, 0, 0);
        store.Save(job);
        Assert.Throws<SqliteException>(() => store.Save(job with { BytesReceived = 1 }));
        Assert.Equal(job, Assert.Single(store.Jobs()));
        Assert.Equal(0, job.Progress);
    }

    [Fact]
    public void ManualPluginsAreDisabledWithoutForgettingTheirVersion()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var official = new InstalledPlugin("a", "1.0.0", true, false);
        var manual = new InstalledPlugin("b", "2.0.0", true, true);
        store.Save(official);
        store.Save(manual);
        store.DisableManualPlugins();
        var restored = new SqliteStateStore(temp.Paths).Plugins();
        Assert.Equal([official, manual with { Enabled = false }], restored);
    }

    [Fact]
    public void RetentionSkipsOldUndatedFilesAndUnfinishedPackages()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var path = Path.Combine(temp.Paths.Root, "keep.txt");
        File.WriteAllText(path, "saved");
        var old = new DownloadJob("old", "old", path, JobState.Completed, 5, 5, Finished: DateTimeOffset.UtcNow.AddDays(-32));
        store.SaveJobs([old, old with { Id = "unknown", PackageId = "unknown", Finished = null },
            old with { Id = "part", PackageId = "pending" },
            old with { Id = "other", PackageId = "pending", State = JobState.Failed, Finished = null }]);
        using var queue = new DownloadScheduler(store, 1);
        Assert.Equal(0, queue.ExpireHistory(0));
        Assert.Equal(1, queue.ExpireHistory(2));
        Assert.Equal(3, store.Jobs().Count);
        Assert.Equal("saved", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(StartupInstallMode.Off)]
    [InlineData(StartupInstallMode.App)]
    [InlineData(StartupInstallMode.AppAndPlugins)]
    public void StartupInstallChoiceSurvivesRestartAndBackup(StartupInstallMode mode)
    {
        using var temp = new TestDirectory();
        var store = new JsonPreferences(temp.Paths);
        File.WriteAllText(temp.Paths.Preferences, "{}");
        Assert.Equal(StartupInstallMode.Off, store.Read().AutoInstall);
        var settings = store.Read() with { AutoInstall = mode };
        store.Save(settings);
        Assert.Equal(mode, store.Read().AutoInstall);
        Assert.Equal(mode, JsonPreferences.Import(JsonPreferences.Export(settings), new Preferences()).AutoInstall);
        var previous = """{"Format":2,"Settings":{"Theme":"Light"}}""";
        Assert.Equal(mode, JsonPreferences.Import(previous, settings).AutoInstall);
    }

    [Fact]
    public void BackupsRoundTripPortableValuesOnly()
    {
        var source = new Preferences(BaseTheme.Midnight, ShowSpeed: false, TorrentClient: "private-client",
            DownloadDirectory: "private-folder", MonitorClipboard: true, AutoExtract: true, CleanArchives: true, RetentionIndex: 1);
        var json = JsonPreferences.Export(source);
        Assert.DoesNotContain("private-", json);
        var restored = JsonPreferences.Import(json, new Preferences());
        Assert.Equal(source with { DownloadDirectory = null, TorrentClient = null }, restored);
        Assert.Throws<InvalidDataException>(() => JsonPreferences.Import(json.Replace("\"MaxTransfers\": 4",
            "\"MaxTransfers\": 99", StringComparison.Ordinal), source));
    }

    [Fact]
    public void BackupsRestoreClipboardAndOptionalLocalValuesWithLegacyFallback()
    {
        using var temp = new TestDirectory();
        var source = new Preferences(DownloadDirectory: temp.Paths.Root, Tray: true, AutoRefresh: false, CloseToTray: true,
            MonitorClipboard: true, AutoExtract: true, CleanArchives: true, RetentionIndex: 3);
        var full = JsonPreferences.Export(source, true, true);
        var preview = JsonPreferences.Preview(full, new Preferences());
        Assert.True(preview.Startup);
        Assert.True(preview.Local);
        Assert.Equal(source, preview.Settings);
        var portable = JsonPreferences.Export(source);
        Assert.DoesNotContain("private-client", portable);
        var imported = JsonPreferences.Import(portable, new Preferences(TorrentClient: "private-client"));
        Assert.True(imported.MonitorClipboard && imported.CloseToTray && imported.CleanArchives);
        Assert.Equal("private-client", imported.TorrentClient);
        var legacy = JsonPreferences.Import("""{"Format":1,"Settings":{"Tray":true,"MonitorClipboard":false}}""", source);
        Assert.True(legacy.MonitorClipboard && legacy.AutoExtract && legacy.CleanArchives);
        Assert.Equal(3, legacy.RetentionIndex);
        Assert.False(legacy.AutoRefresh);
        var unavailable = JsonPreferences.Export(source with { TorrentClient = "unknown" }, true);
        Assert.Throws<InvalidDataException>(() => JsonPreferences.Import(unavailable, source));
    }

    [Fact]
    public void AddingRecentSearchesPreservesVersionSevenJobsAndPlugins()
    {
        using var temp = new TestDirectory();
        var store = new SqliteStateStore(temp.Paths);
        var job = new DownloadJob("1", "pkg", "test.zip", JobState.Queued, 0, 8);
        var plugin = new InstalledPlugin("org.example.test", "1.0.0", true, false);
        store.Save(job);
        store.Save(plugin);
        using (var db = new SqliteConnection($"Data Source={temp.Paths.Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE recent_searches; ALTER TABLE jobs DROP COLUMN source_plugin; PRAGMA user_version = 7";
            command.ExecuteNonQuery();
        }
        var updated = new SqliteStateStore(temp.Paths);
        Assert.Empty(updated.RecentSearches());
        updated.RememberSearch("Orbit");
        updated.RememberSearch("A's Adventure");
        var restarted = new SqliteStateStore(temp.Paths);
        Assert.Equal(["A's Adventure", "Orbit"], restarted.RecentSearches());
        Assert.Equal(job, Assert.Single(restarted.Jobs()));
        Assert.Equal(plugin, Assert.Single(restarted.Plugins()));
    }

    [Fact]
    public void FutureSchemaIsRejected()
    {
        using var temp = new TestDirectory();
        using (var db = new SqliteConnection($"Data Source={temp.Paths.Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA user_version = 99";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => new SqliteStateStore(temp.Paths));
    }
}
