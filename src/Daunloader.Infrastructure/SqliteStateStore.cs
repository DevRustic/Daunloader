// Stores the queue, installed plugins and recent searches in SQLite.
using Daunloader.Core;
using Microsoft.Data.Sqlite;

namespace Daunloader.Infrastructure;

public sealed partial class SqliteStateStore : IStateStore, IDeveloperModeStore
{
    private readonly string connectionString;
    private readonly SourceProtection sources;

    public SqliteStateStore(UserPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        sources = new SourceProtection(paths);
        Directory.CreateDirectory(paths.Root);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.Database,
            Pooling = false
        }.ToString();

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        switch ((long)command.ExecuteScalar()!)
        {
            case 0:
                command.CommandText = """
                    CREATE TABLE jobs (
                        id TEXT PRIMARY KEY NOT NULL,
                        package_id TEXT NOT NULL,
                        path TEXT NOT NULL,
                        state TEXT NOT NULL CHECK(state IN ('Active','Queued','Paused','Completed','Failed')),
                        received INTEGER NOT NULL CHECK(received >= 0),
                        total INTEGER NOT NULL CHECK(total >= received)
                    );
                    CREATE TABLE plugins (
                        id TEXT PRIMARY KEY NOT NULL,
                        version TEXT NOT NULL,
                        enabled INTEGER NOT NULL,
                        manual INTEGER NOT NULL
                    );
                    PRAGMA user_version = 1;
                    """;
                command.ExecuteNonQuery();
                goto case 1;
            case 1:
                // NULL represents an unknown length. Preserve row order and the existing plugin inventory.
                command.CommandText = """
                    ALTER TABLE jobs RENAME TO previous_jobs;
                    CREATE TABLE jobs (
                        id TEXT PRIMARY KEY NOT NULL,
                        package_id TEXT NOT NULL,
                        path TEXT NOT NULL,
                        state TEXT NOT NULL CHECK(state IN ('Active','Queued','Paused','Completed','Failed')),
                        received INTEGER NOT NULL CHECK(received >= 0),
                        total INTEGER CHECK(total >= received),
                        source TEXT,
                        etag TEXT,
                        error TEXT
                    );
                    INSERT INTO jobs (id, package_id, path, state, received, total)
                        SELECT id, package_id, path, state, received, total FROM previous_jobs ORDER BY rowid;
                    DROP TABLE previous_jobs;
                    PRAGMA user_version = 2;
                    """;
                command.ExecuteNonQuery();
                goto case 2;
            case 2:
                command.CommandText = """
                    ALTER TABLE jobs ADD COLUMN package_name TEXT;
                    ALTER TABLE jobs ADD COLUMN sha256 TEXT;
                    ALTER TABLE jobs ADD COLUMN extracted_to TEXT;
                    PRAGMA user_version = 3;
                    """;
                command.ExecuteNonQuery();
                goto case 3;
            case 3:
                command.CommandText = """
                    ALTER TABLE jobs ADD COLUMN priority INTEGER;
                    PRAGMA user_version = 4;
                    """;
                command.ExecuteNonQuery();
                goto case 4;
            case 4:
                command.CommandText = """
                    ALTER TABLE jobs ADD COLUMN archive_kept INTEGER NOT NULL DEFAULT 0;
                    PRAGMA user_version = 5;
                    """;
                command.ExecuteNonQuery();
                goto case 5;
            case 5:
                command.CommandText = """
                    ALTER TABLE jobs ADD COLUMN added INTEGER;
                    ALTER TABLE jobs ADD COLUMN finished INTEGER;
                    PRAGMA user_version = 6;
                    """;
                command.ExecuteNonQuery();
                goto case 6;
            case 6:
                command.CommandText = """
                    ALTER TABLE jobs ADD COLUMN file_condition TEXT NOT NULL DEFAULT 'Original';
                    ALTER TABLE jobs ADD COLUMN checked_write INTEGER;
                    ALTER TABLE jobs ADD COLUMN extraction_error TEXT;
                    ALTER TABLE jobs ADD COLUMN output_missing INTEGER NOT NULL DEFAULT 0;
                    PRAGMA user_version = 7;
                    """;
                command.ExecuteNonQuery();
                goto case 7;
            case 7:
                command.CommandText = """
                    CREATE TABLE recent_searches (query TEXT NOT NULL);
                    PRAGMA user_version = 8;
                    """;
                command.ExecuteNonQuery();
                goto case 8;
            case 8:
                command.CommandText = """
                    ALTER TABLE jobs ADD COLUMN source_plugin TEXT;
                    PRAGMA user_version = 9;
                    """;
                command.ExecuteNonQuery();
                break;
            case 9:
                break;
            default:
                throw new InvalidDataException("Unsupported database schema.");
        }

        InitializeLocalPlugins(command);
        command.CommandText = "CREATE TABLE IF NOT EXISTS search_titles (query TEXT PRIMARY KEY, title TEXT NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT id, source FROM jobs WHERE source IS NOT NULL AND source NOT LIKE 'protected:%'";
        List<(string Id, string Source)> legacy = [];
        using (var reader = command.ExecuteReader())
            while (reader.Read()) legacy.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var (id, link) in legacy)
        {
            var value = Uri.TryCreate(link, UriKind.Absolute, out var url) ? sources.Protect(id, url) : null;
            Run(connection, transaction, "UPDATE jobs SET source=$source WHERE id=$id", ("$id", id), ("$source", value));
        }
        transaction.Commit();
    }

    public IReadOnlyList<string> RecentSearches(int offset = 0, int count = int.MaxValue) =>
        Query("SELECT query FROM recent_searches ORDER BY rowid LIMIT $count OFFSET $offset",
            row => row.GetString(0), ("$count", count), ("$offset", offset));

    public void RememberSearch(string title, string? linkedTitle = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        using var connection = Open();
        connection.CreateCollation("TITLE", StringComparer.OrdinalIgnoreCase.Compare);
        using var transaction = connection.BeginTransaction();
        Run(connection, transaction, "DELETE FROM recent_searches WHERE query=$title COLLATE TITLE", ("$title", title));
        // Previous releases stored the newest title first. Prepend without rewriting older entries.
        Run(connection, transaction, """
            INSERT INTO recent_searches(rowid, query)
            SELECT COALESCE(MIN(rowid), 1) - 1, $title FROM recent_searches
            """, ("$title", title));
        if (linkedTitle != null)
            Run(connection, transaction, "INSERT OR REPLACE INTO search_titles(query,title) VALUES($query,$title)",
                ("$query", title), ("$title", linkedTitle));
        transaction.Commit();
    }

    public void ForgetSearch(string? title)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Run(db, transaction, "DELETE FROM recent_searches WHERE $title IS NULL OR query=$title", ("$title", title));
        Run(db, transaction, "DELETE FROM search_titles WHERE $title IS NULL OR query=$title COLLATE NOCASE", ("$title", title));
        transaction.Commit();
    }

    public string? RecallTitle(string query) =>
        Query("SELECT title FROM search_titles WHERE query=$query", row => row.GetString(0), ("$query", query)).SingleOrDefault();

    public void Save(DownloadJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var connection = Open();
        SaveJob(connection, null, job);
    }

    public void SaveOrder(IReadOnlyList<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        for (var i = 0; i < ids.Count; i++)
        {
            Run(db, transaction, "UPDATE jobs SET priority=$value WHERE id=$id", ("$value", i), ("$id", ids[i]));
        }

        transaction.Commit();
    }

    public void SaveJobs(IReadOnlyList<DownloadJob> jobs, IReadOnlyCollection<string>? removeIds = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count == 0 && removeIds is not { Count: > 0 }) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (removeIds is { Count: > 0 })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM jobs WHERE id=$id";
            var parameter = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var id in removeIds)
            {
                parameter.Value = id;
                command.ExecuteNonQuery();
            }
        }
        foreach (var job in jobs)
        {
            SaveJob(connection, transaction, job);
        }

        transaction.Commit();
    }

    private void SaveJob(SqliteConnection connection, SqliteTransaction? transaction, DownloadJob job)
    {
        Run(connection, transaction, """
            INSERT INTO jobs (id, package_id, path, state, received, total, source, etag, error, package_name, sha256, extracted_to, archive_kept, added, finished,
                file_condition, checked_write, extraction_error, output_missing, source_plugin)
            VALUES ($id, $package, $path, $state, $received, $total, $source, $etag, $error,
                $packageName, $sha, $extracted, $kept, $added, $finished, $condition, $write, $issue, $missing, $plugin)
            ON CONFLICT(id) DO UPDATE SET package_id=excluded.package_id, path=excluded.path,
                state=excluded.state, received=excluded.received, total=excluded.total,
                source=excluded.source, etag=excluded.etag, error=excluded.error,
                package_name=excluded.package_name, sha256=excluded.sha256, extracted_to=excluded.extracted_to,
                archive_kept=excluded.archive_kept, added=excluded.added, finished=excluded.finished,
                file_condition=excluded.file_condition, checked_write=excluded.checked_write,
                extraction_error=excluded.extraction_error, output_missing=excluded.output_missing, source_plugin=excluded.source_plugin
            """, ("$id", job.Id), ("$package", job.PackageId), ("$path", job.FilePath),
            ("$state", job.State.ToString()), ("$received", job.BytesReceived), ("$total", job.TotalBytes),
            ("$source", sources.Protect(job.Id, job.Source)), ("$etag", job.EntityTag), ("$error", job.Error),
            ("$packageName", job.PackageName), ("$sha", job.Sha256), ("$extracted", job.ExtractedTo), ("$kept", job.ArchiveKept),
            ("$added", job.Added?.ToUnixTimeMilliseconds()), ("$finished", job.Finished?.ToUnixTimeMilliseconds()),
            ("$condition", job.Condition.ToString()), ("$write", job.CheckedWriteTicks),
            ("$issue", job.ExtractionError), ("$missing", job.OutputMissing), ("$plugin", job.SourcePlugin));
    }

    public void Save(InstalledPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        Execute("""
            INSERT INTO plugins VALUES ($id, $version, $enabled, $manual)
            ON CONFLICT(id) DO UPDATE SET version=excluded.version, enabled=excluded.enabled, manual=excluded.manual
            """, ("$id", plugin.Id), ("$version", plugin.Version), ("$enabled", plugin.Enabled),
            ("$manual", plugin.IsManual));
    }

    public void RemovePlugin(string id) => Execute("DELETE FROM plugins WHERE id=$id", ("$id", id));

    public void DisableManualPlugins() =>
        Execute("UPDATE plugins SET enabled=0 WHERE manual=1 AND enabled=1");

    public void PauseActiveJobs() =>
        Execute("UPDATE jobs SET state='Paused' WHERE state='Active'");

    public IReadOnlyList<DownloadJob> Jobs() =>
        Query("SELECT id, package_id, path, state, received, total, source, etag, error, package_name, sha256, extracted_to, archive_kept, added, finished, file_condition, checked_write, extraction_error, output_missing, source_plugin FROM jobs ORDER BY priority IS NULL, priority, rowid",
            row => new DownloadJob(row.GetString(0), row.GetString(1), row.GetString(2),
                Enum.Parse<JobState>(row.GetString(3)), row.GetInt64(4), row.IsDBNull(5) ? null : row.GetInt64(5),
                row.IsDBNull(6) ? null : sources.Read(row.GetString(0), row.GetString(6)), row.IsDBNull(7) ? null : row.GetString(7),
                row.IsDBNull(8) ? null : row.GetString(8), PackageName: row.IsDBNull(9) ? null : row.GetString(9),
                Sha256: row.IsDBNull(10) ? null : row.GetString(10), ExtractedTo: row.IsDBNull(11) ? null : row.GetString(11),
                ArchiveKept: row.GetBoolean(12),
                Added: row.IsDBNull(13) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(13)),
                Finished: row.IsDBNull(14) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(14)),
                Condition: Enum.Parse<FileCondition>(row.GetString(15)), CheckedWriteTicks: row.IsDBNull(16) ? null : row.GetInt64(16),
                ExtractionError: row.IsDBNull(17) ? null : row.GetString(17), OutputMissing: row.GetBoolean(18),
                SourcePlugin: row.IsDBNull(19) ? null : row.GetString(19)));

    public IReadOnlyList<InstalledPlugin> Plugins() =>
        Query("SELECT id, version, enabled, manual FROM plugins ORDER BY id",
            row => new InstalledPlugin(row.GetString(0), row.GetString(1), row.GetBoolean(2), row.GetBoolean(3)));

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        Run(connection, null, "PRAGMA secure_delete=ON");
        return connection;
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = Open();
        Run(connection, null, sql, parameters);
    }

    private static void Run(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        List<T> rows = [];
        while (reader.Read())
        {
            rows.Add(map(reader));
        }

        return rows;
    }
}
