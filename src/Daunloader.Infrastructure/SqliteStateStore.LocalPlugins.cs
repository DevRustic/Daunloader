// Keep local approvals with the inventory, outside portable preferences and backups.
using Daunloader.Core;
using Microsoft.Data.Sqlite;

namespace Daunloader.Infrastructure;

public sealed partial class SqliteStateStore
{
    private static void InitializeLocalPlugins(SqliteCommand command)
    {
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS developer_mode (enabled INTEGER PRIMARY KEY CHECK(enabled = 1));
            CREATE TABLE IF NOT EXISTS local_plugins (
                id TEXT PRIMARY KEY NOT NULL,
                origin TEXT NOT NULL,
                folder INTEGER NOT NULL,
                fingerprint TEXT NOT NULL,
                package BLOB NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    bool IDeveloperModeStore.DeveloperMode =>
        Query("SELECT enabled FROM developer_mode WHERE enabled=1", row => row.GetBoolean(0)).Count == 1;

    void IDeveloperModeStore.SaveDeveloperMode(bool enabled)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        if (enabled) Run(db, transaction, "INSERT OR IGNORE INTO developer_mode VALUES (1)");
        else
        {
            Run(db, transaction, "DELETE FROM developer_mode");
            Run(db, transaction, "UPDATE plugins SET enabled=0 WHERE manual=1");
        }
        transaction.Commit();
    }

    internal void SaveLocal(LocalPluginReview review)
    {
        var archive = review.Package.ToArchive();
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO plugins (id, version, enabled, manual)
            SELECT $id, $version, 1, 1 WHERE EXISTS (SELECT 1 FROM developer_mode WHERE enabled=1)
            ON CONFLICT(id) DO UPDATE SET version=excluded.version, enabled=1 WHERE manual=1
            """;
        command.Parameters.AddWithValue("$id", review.Release.Id);
        command.Parameters.AddWithValue("$version", review.Release.Version);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Cannot replace this plugin.");
        Run(db, transaction, """
            INSERT OR REPLACE INTO local_plugins VALUES ($id, $origin, $folder, $fingerprint, $package)
            """, ("$id", review.Release.Id), ("$origin", review.Path), ("$folder", review.IsFolder),
            ("$fingerprint", review.Package.Fingerprint), ("$package", archive));
        transaction.Commit();
    }

    internal LocalPluginReview? ReadLocal(InstalledPlugin plugin)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        // Allow room for ZIP headers when the approved files fill the package budget.
        command.CommandText = """
            SELECT origin, folder, fingerprint, package FROM local_plugins
            WHERE id=$id AND length(package) <= $limit
            """;
        command.Parameters.AddWithValue("$id", plugin.Id);
        command.Parameters.AddWithValue("$limit", PluginPackage.Limit + (32 << 10));
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var package = PluginPackage.FromArchive((byte[])row[3]);
        if (package.Fingerprint != row.GetString(2)) throw new InvalidDataException("Local copy changed.");
        var review = new LocalPluginReview(row.GetString(0), row.GetBoolean(1), package);
        if (review.Release.Id != plugin.Id || review.Release.Version != plugin.Version)
            throw new InvalidDataException("Local copy does not match the installed plugin.");
        return review;
    }

    internal void RemoveLocal(string id)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Run(db, transaction, "DELETE FROM local_plugins WHERE id=$id", ("$id", id));
        Run(db, transaction, "DELETE FROM plugins WHERE id=$id AND manual=1", ("$id", id));
        transaction.Commit();
    }
}
