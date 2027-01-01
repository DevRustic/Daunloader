// Keeps an optional store catalog searchable while a worker syncs changes in the background.
using System.Globalization;
using Daunloader.Core;
using Daunloader.PluginContracts;
using Microsoft.Data.Sqlite;

namespace Daunloader.Infrastructure;

internal readonly record struct IndexProgress(int Titles, DateTimeOffset? LastSuccess, int Pages);

internal sealed class IndexedGames(IGameIndexProvider provider, UserPaths paths, bool local) : IGameProvider
{
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromDays(7);
    private readonly string file = Path.Combine(paths.Cache, "Catalogs", (local ? "_local." : "") + provider.Id + ".db");
    public string Id => provider.Id;
    public string IdPrefix => provider.Index.Prefix;
    public IReadOnlyList<PluginSetting> Settings => provider.Settings;
    public string? Validate(IReadOnlyDictionary<string, string> values) => provider.Validate(values);
    public void Configure(IReadOnlyDictionary<string, string> values) => provider.Configure(values);
    public Task TestAsync(CancellationToken cancellationToken) => provider.TestAsync(cancellationToken);

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    // The watermark advances only after the last page. A cancelled refresh can safely replay upserts.
    // A periodic full sync removes titles that the provider no longer lists.
    internal async Task<TimeSpan> RefreshAsync(DateTimeOffset now, CancellationToken token,
        IProgress<IndexProgress>? progress = null, bool force = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS titles (id INTEGER PRIMARY KEY, title TEXT NOT NULL, folded TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sync (stamp INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS reconcile (stamp INTEGER NOT NULL);
            SELECT COALESCE(MAX(stamp), 0) FROM sync;
            """;
        var stamp = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT COALESCE(MAX(stamp), 0) FROM reconcile";
        var reconciled = (long)command.ExecuteScalar()!;
        var start = now.ToUnixTimeSeconds();
        command.CommandText = "SELECT COUNT(*) FROM titles";
        void Report(int pages, long success)
        {
            if (progress == null) return;
            var total = checked((int)(long)command.ExecuteScalar()!);
            progress.Report(new(total, success > 0 ? DateTimeOffset.FromUnixTimeSeconds(success) : null, pages));
        }
        Report(0, stamp);
        if (!force && stamp > 0 && start >= stamp && start - stamp < 86400)
            return TimeSpan.FromSeconds(86400 - (start - stamp));
        var full = stamp == 0 || reconciled == 0 || start < stamp || start < reconciled
            || start - reconciled >= (long)ReconcileInterval.TotalSeconds;
        var since = full ? 0 : Math.Max(0, stamp - 60);
        if (full)
        {
            using var setup = db.CreateCommand();
            setup.CommandText = "CREATE TEMP TABLE IF NOT EXISTS seen (id INTEGER PRIMARY KEY); DELETE FROM seen;";
            setup.ExecuteNonQuery();
        }
        uint cursor = 0;
        for (var i = 0; i < 128; i++)
        {
            token.ThrowIfCancellationRequested();
            var page = await provider.ReadPageAsync(since, cursor, token).ConfigureAwait(false);
            if (page?.Entries is not { Length: <= 10000 } || page.Next <= cursor)
                throw new InvalidDataException("Invalid catalog page.");
            token.ThrowIfCancellationRequested();
            using var tx = db.BeginTransaction();
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR REPLACE INTO titles(id, title, folded) VALUES($id, $title, $folded)";
            var id = insert.Parameters.Add("$id", SqliteType.Integer);
            var title = insert.Parameters.Add("$title", SqliteType.Text);
            var folded = insert.Parameters.Add("$folded", SqliteType.Text);
            insert.Prepare();
            using var seen = full ? db.CreateCommand() : null;
            if (seen != null)
            {
                seen.Transaction = tx;
                seen.CommandText = "INSERT OR IGNORE INTO seen(id) VALUES($id)";
                seen.Parameters.Add("$id", SqliteType.Integer);
                seen.Prepare();
            }
            foreach (var row in page.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (row is not { Id: > 0, Title.Length: > 0 and <= 160 } || row.Title.Any(char.IsControl)) continue;
                id.Value = (long)row.Id;
                title.Value = row.Title;
                folded.Value = row.Title.ToUpperInvariant();
                insert.ExecuteNonQuery();
                if (seen != null)
                {
                    seen.Parameters["$id"].Value = (long)row.Id;
                    seen.ExecuteNonQuery();
                }
            }
            if (page.Next is not uint next)
            {
                using var finish = db.CreateCommand();
                finish.Transaction = tx;
                finish.CommandText = "DELETE FROM sync; INSERT INTO sync VALUES ($start);";
                finish.Parameters.AddWithValue("$start", start);
                if (full)
                {
                    finish.CommandText += " DELETE FROM titles WHERE id NOT IN (SELECT id FROM seen); DELETE FROM reconcile; INSERT INTO reconcile VALUES ($start);";
                    finish.ExecuteNonQuery();
                }
                else
                {
                    finish.ExecuteNonQuery();
                }
                tx.Commit();
                Report(i + 1, start);
                return TimeSpan.FromDays(1);
            }
            tx.Commit();
            Report(i + 1, stamp);
            cursor = next;
        }
        throw new InvalidDataException("Catalog page limit exceeded.");
    }

    private List<Game> Read(string? query, uint id, int limit, CancellationToken token)
    {
        if (!File.Exists(file)) return [];
        using var db = Open();
        using var command = db.CreateCommand();
        if (query == null)
        {
            command.CommandText = "SELECT id, title FROM titles WHERE id=$id";
            command.Parameters.AddWithValue("$id", (long)id);
        }
        else
        {
            command.CommandText = """
                SELECT id, title FROM titles WHERE instr(folded, $q) > 0
                ORDER BY folded = $q DESC, instr(folded, $q) = 1 DESC, length(title), id LIMIT $limit
                """;
            command.Parameters.AddWithValue("$q", query.ToUpperInvariant());
            command.Parameters.AddWithValue("$limit", limit);
        }
        using var rows = command.ExecuteReader();
        var result = new List<Game>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var app = checked((uint)rows.GetInt64(0));
            var identifier = app.ToString(CultureInfo.InvariantCulture);
            var link = new StoreLink(provider.Index.Store, new Uri(provider.Index.StoreBase, identifier + "/"), identifier);
            result.Add(new Game(app, rows.GetString(1), "", "", "", "", null, Stores: [link]));
        }
        return result;
    }

    public Task<IReadOnlyList<Game>> SearchAsync(string query, bool suggestions, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<Game>>(() => Read(query, 0, suggestions ? 7 : 50, cancellationToken), cancellationToken);

    public Task<Game?> DetailsAsync(uint id, bool steam, CancellationToken cancellationToken) =>
        Task.Run(() => Read(null, id, 1, cancellationToken).SingleOrDefault(), cancellationToken);

    public Task<IReadOnlyList<Game>> PopularAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Game>>([]);
    public Task<IReadOnlyList<Game>> WeekAsync(DateOnly start, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Game>>([]);
}
