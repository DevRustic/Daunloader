// Runs the queue, schedules retries and limits how many downloads run at once.
using Daunloader.Core;

namespace Daunloader.Infrastructure;

/// <summary>One scheduler per profile. Only an explicit add or resume can initiate a request.</summary>
public sealed partial class DownloadScheduler : IDisposable
{
    private readonly Lock gate = new();
    private readonly Lock persistGate = new();
    private readonly IStateStore state;
    private readonly RecoveryLog? log;
    private readonly HttpClient client;
    private readonly HttpClient? pluginClient;
    private readonly List<DownloadJob> jobs;
    private readonly Dictionary<string, (CancellationTokenSource Stop, Task Worker)> running = [];
    private readonly TransferBudget budget = new();
    private readonly TimeProvider clock;
    private readonly Func<string, long?> available;
    private readonly Func<string, Uri, CancellationToken, Task<Uri>>? resolve;
    private readonly HashSet<(string Package, string Host)> resolving = [];
    private readonly Dictionary<string, (int Count, DateTimeOffset Due)> retries = [];
    private readonly HashSet<string> deferred = [];
    private Preferences policy = new();
    private int limit;
    private bool stopping;
    private IReadOnlyList<DownloadJob>? snapshot;
    public int InterruptedCount { get; }

    public DownloadScheduler(IStateStore state, int maxTransfers, HttpMessageHandler? handler = null,
        TimeProvider? clock = null, Func<string, long?>? available = null,
        Func<string, Uri, CancellationToken, Task<Uri>>? resolve = null, RecoveryLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        this.state = state;
        this.log = log;
        this.clock = clock ?? TimeProvider.System;
        this.available = available ?? FreeSpace;
        this.resolve = resolve;
        jobs = [.. state.Jobs()];
        InterruptedCount = PausePending();
        limit = Math.Clamp(maxTransfers, 1, Preferences.MaximumTransfers);
        if (handler == null && resolve != null)
        {
            pluginClient = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ConnectCallback = Hosting.NetworkBroker.ConnectAsync
            })
            { Timeout = TimeSpan.FromSeconds(45) };
        }
        client = new HttpClient(handler ?? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
    }

    public IReadOnlyList<DownloadJob> Current
    {
        get
        {
            lock (gate)
            {
                return snapshot ??= Array.AsReadOnly(jobs.ToArray());
            }
        }
    }

    public DownloadJob[] Snapshot()
    {
        lock (gate)
        {
            return [.. jobs];
        }
    }

    private static long? FreeSpace(string directory)
    {
        try
        {
            return DriveInfo.GetDrives().Where(d => directory.StartsWith(d.Name,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                .MaxBy(d => d.Name.Length)?.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public int ExpireHistory(int retentionIndex)
    {
        var days = retentionIndex switch { 1 => 7, 2 => 30, 3 => 90, 4 => 365, _ => 0 };
        return days == 0 ? 0 : ClearCompletedHistory(clock.GetUtcNow().AddDays(-days));
    }

    public int ClearCompletedHistory(IReadOnlySet<string> selected) =>
        ClearCompletedHistory(null, selected ?? throw new ArgumentNullException(nameof(selected)));

    private int ClearCompletedHistory(DateTimeOffset? before, IReadOnlySet<string>? selected = null)
    {
        lock (gate)
        {
            var expired = jobs.GroupBy(j => j.PackageId)
                .Where(g => g.All(j => j.State == JobState.Completed && !running.ContainsKey(j.Id)
                    && (selected == null || selected.Contains(j.Id)) && (before == null || j.Finished < before)))
                .SelectMany(g => g).Select(j => j.Id).ToHashSet();
            if (expired.Count == 0) return 0;
            state.SaveJobs([], expired);
            snapshot = null;
            return jobs.RemoveAll(j => expired.Contains(j.Id));
        }
    }

    public void Configure(Preferences options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (gate)
        {
            policy = options;
            budget.KiB = options.SpeedKiB;
            limit = Math.Clamp(options.MaxTransfers, 1, Preferences.MaximumTransfers);
            Tick();
        }
    }

    public void Tick()
    {
        lock (gate)
        {
            if (!policy.AllowsHour(clock.GetLocalNow().Hour))
            {
                foreach (var (id, transfer) in running.Where(p => !p.Value.Stop.IsCancellationRequested).ToArray())
                {
                    deferred.Add(id);
                    transfer.Stop.Cancel();
                }
            }
            else
            {
                Schedule();
            }
        }
    }

    public void MovePackage(string package, string target)
    {
        lock (gate)
        {
            if (package == target)
            {
                return;
            }

            var groups = jobs.GroupBy(j => j.PackageId).ToList();
            var from = groups.FindIndex(g => g.Key == package);
            var to = groups.FindIndex(g => g.Key == target);
            if (from < 0 || to < 0 || !groups[from].Any(j => j.State is JobState.Queued or JobState.Paused))
            {
                return;
            }

            var moved = groups[from];
            groups.RemoveAt(from);
            groups.Insert(to, moved);
            var ordered = groups.SelectMany(g => g).ToArray();
            state.SaveOrder(ordered.Select(j => j.Id).ToArray());
            snapshot = null;
            jobs.Clear();
            jobs.AddRange(ordered);
        }
    }

    public static bool IsDirectLink(Uri source) =>
        source is { IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo.Length: 0, Host.Length: > 0 };

    public static string SuggestedName(Uri source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var name = Uri.UnescapeDataString(source.Segments[^1]).Trim().TrimEnd('.');
        if (name.Length is 0 or > 160 || name.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c)
            || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
        {
            return "download.bin";
        }

        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
            || stem.StartsWith("LPT", StringComparison.Ordinal))) ? "download.bin" : name;
    }

    public void Add(Uri source, string directory) => AddPackage([new DownloadItem(source)], directory, null);

    public static bool ValidFileName(string name) =>
        name.Length is > 0 and <= 160 && name is not "." and not ".." &&
        SuggestedName(new Uri($"https://example.invalid/{Uri.EscapeDataString(name)}")) == name;

    public void AddPackage(IReadOnlyList<DownloadItem> items, string directory, string? name, string? sourcePlugin = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count < 1 || items.Count > (sourcePlugin == null ? 100 : 1000) || !Path.IsPathFullyQualified(directory)
            || items.Any(item => !IsDirectLink(item.Source) || item.FileName != null && !ValidFileName(item.FileName)
                || sourcePlugin != null && (item.Source.Scheme != "https" || item.FileName == null) || item.Sha256 is { } hash
                && (hash.Length != 64 || !hash.All(Uri.IsHexDigit))))
        {
            throw new ArgumentException("Invalid link, checksum or destination.");
        }

        lock (gate)
        {
            if (policy.HttpsOnly && items.Any(item => item.Source.Scheme != "https"))
                throw new ArgumentException("HTTPS required");
            var package = Guid.NewGuid().ToString("N");
            var paths = jobs.Where(j => !j.ArchiveRemoved).Select(j => j.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<DownloadJob> batch = [];
            foreach (var item in items)
            {
                var file = item.FileName ?? SuggestedName(item.Source);
                var path = Path.Combine(directory, file);
                for (var n = 1; File.Exists(path) || Directory.Exists(path) || !paths.Add(path); n++)
                {
                    path = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(file)} ({n}){Path.GetExtension(file)}");
                }

                var id = Guid.NewGuid().ToString("N");
                batch.Add(new DownloadJob(id, items.Count == 1 ? id : package, path, JobState.Queued, 0, null,
                    new Uri(item.Source.GetLeftPart(UriPartial.Query)), PackageName: name, Sha256: item.Sha256,
                    Added: clock.GetUtcNow(), SourcePlugin: sourcePlugin));
            }

            state.SaveJobs(batch);
            snapshot = null;
            jobs.AddRange(batch);
            foreach (var job in batch) log?.Record(LogEvent.Added, job);
            Schedule();
        }
    }

    public void SetPaused(IReadOnlySet<string> ids, bool paused)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (gate)
        {
            // Pause the whole selection before a draining worker can schedule another part.
            var updates = jobs.Index().Where(p => ids.Contains(p.Item.Id) && p.Item.Pending == paused &&
                p.Item.Source != null && p.Item.State != JobState.Completed && !running.ContainsKey(p.Item.Id))
                .Select(p => (p.Index, Job: p.Item with { State = paused ? JobState.Paused : JobState.Queued, Error = null }))
                .ToArray();
            if (updates.Length > 0)
            {
                state.SaveJobs(updates.Select(p => p.Job).ToArray());
                foreach (var (index, job) in updates)
                {
                    retries.Remove(job.Id);
                    deferred.Remove(job.Id);
                    jobs[index] = job;
                }
                snapshot = null;
            }
            if (paused)
            {
                foreach (var (id, transfer) in running.Where(p => ids.Contains(p.Key)).ToArray())
                {
                    deferred.Remove(id);
                    transfer.Stop.Cancel();
                }
            }
            else if (updates.Length > 0) Schedule();
        }
    }

    public void Toggle(string id)
    {
        lock (gate)
        {
            var job = jobs.Find(j => j.Id == id);
            if (job != null) SetPaused(new HashSet<string> { id }, job.Pending);
        }
    }

    private void Save(DownloadJob job)
    {
        lock (persistGate) state.Save(job);
        SaveMemory(job);
    }

    private void SaveMemory(DownloadJob job)
    {
        snapshot = null;
        var index = jobs.FindIndex(j => j.Id == job.Id);
        if (index < 0)
        {
            jobs.Add(job);
        }
        else
        {
            jobs[index] = job;
        }
    }

    private void Schedule()
    {
        var now = clock.GetUtcNow();
        while (!stopping && running.Count < limit && policy.AllowsHour(clock.GetLocalNow().Hour)
            && jobs.Find(j => j.State == JobState.Queued && retries.GetValueOrDefault(j.Id).Due <= now
                && (Mirror(j) is not { } key || !resolving.Contains(key))) is { } next)
        {
            var job = next with { State = JobState.Active, Error = null };
            Save(job);
            if (Mirror(job) is { } mirror) resolving.Add(mirror);
            var stop = new CancellationTokenSource();
            running.Add(job.Id, (stop, Task.Run(() => RunAsync(job, stop.Token))));
        }
    }

    private async Task RunAsync(DownloadJob job, CancellationToken token)
    {
        // Resolve one part per mirror at a time. Once a link is ready, its transfer can
        // overlap the next lookup without queuing more calls behind a challenge.
        var mirror = Mirror(job);
        async Task<Uri> ResolveAsync(string plugin, Uri page, CancellationToken cancellationToken)
        {
            var file = await resolve!(plugin, page, cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                if (mirror is { } key) resolving.Remove(key);
                mirror = null;
                Schedule();
            }
            return file;
        }

        var lastPersist = Environment.TickCount64;
        void Report(DownloadJob progress)
        {
            job = progress;
            lock (gate)
            {
                // Keep the live snapshot cheap for the UI. Persist at most once a second outside the gate.
                SaveMemory(job);
            }
            if (Environment.TickCount64 - lastPersist >= 1000)
            {
                lastPersist = Environment.TickCount64;
                lock (persistGate) state.Save(job);
            }
        }

        var attempt = new HttpTransfer(log);
        TransferFailure? failure = null;
        try
        {
            if (job.Source == null) throw new InvalidDataException("Missing source");
            if (policy.HttpsOnly && job.Source.Scheme != "https") throw new InvalidDataException("HTTPS required");
            var transport = job.SourcePlugin == null ? client : pluginClient ?? client;
            job = await attempt.ReceiveAsync(transport, job, Report, budget, available, token,
                resolve == null ? null : ResolveAsync).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            job = job with { State = JobState.Paused };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = TransferFailure.Describe(attempt, ex);
            job = job with { State = JobState.Failed, Error = failure.Detail };
        }

        lock (gate)
        {
            if (mirror is { } held) resolving.Remove(held);
            running.Remove(job.Id, out var transfer);
            var count = retries.GetValueOrDefault(job.Id).Count;
            if (deferred.Remove(job.Id) && !stopping && job.State != JobState.Completed)
            {
                job = job with { State = JobState.Queued, Error = null };
            }
            else if (failure is { Transient: true } && !transfer.Stop.IsCancellationRequested && count < Math.Clamp(policy.RetryCount, 0, 5))
            {
                retries[job.Id] = (count + 1, clock.GetUtcNow().AddSeconds(2 << count));
                job = job with { State = JobState.Queued, Error = $"{job.Error} Retry {count + 1} pending." };
            }
            else
            {
                retries.Remove(job.Id);
            }

            // A file already in flight may fail after another part hit a challenge.
            // Its automatic retry must wait for the user just like the queued parts.
            if (job.State == JobState.Queued && Mirror(job) is { } site &&
                jobs.Any(other => NeedsVerification(other) && Mirror(other) == site))
            {
                retries.Remove(job.Id);
                job = job with { State = JobState.Failed, Error = VerificationError };
            }

            if (failure != null && job.Error != null)
                log?.RecordAttempt(job, failure, count + 1, job.State == JobState.Queued ? 2 << count : 0);
            if (job.State == JobState.Completed) log?.Record(LogEvent.Completed, job);
            transfer.Stop.Dispose();
            job = job with { BytesPerSecond = 0, Finished = job.State == JobState.Completed ? clock.GetUtcNow() : null };
            try
            {
                Save(job);
                if (mirror is { } blocked && NeedsVerification(job)) HoldRemainingParts(blocked);
                Schedule();
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                snapshot = null;
                var detail = $"Could not save progress (SQLite {ex.SqliteExtendedErrorCode}).";
                log?.RecordAttempt(job, new TransferFailure(detail, "SQLite", false), count + 1, 0);
                jobs[jobs.FindIndex(j => j.Id == job.Id)] = job with { Error = $"{job.Error} {detail}".TrimStart() };
            }
        }
    }

    // At startup and after workers drain, persist the remaining queue in one transaction.
    private int PausePending()
    {
        var updates = jobs.Index().Where(p => p.Item.Pending)
            .Select(p => (p.Index, Job: p.Item with { State = JobState.Paused, Error = null, BytesPerSecond = 0 }))
            .ToArray();
        if (updates.Length == 0) return 0;
        state.SaveJobs(updates.Select(p => p.Job).ToArray());
        foreach (var (index, job) in updates) jobs[index] = job;
        snapshot = null;
        return updates.Length;
    }

    public void PauseAll()
    {
        Task[] workers;
        lock (gate)
        {
            stopping = true;
            retries.Clear();
            deferred.Clear();
            workers = running.Values.Select(t => t.Worker).ToArray();
            foreach (var transfer in running.Values.ToArray())
            {
                transfer.Stop.Cancel();
            }
        }

        // Workers never dispatch to the UI. Drain file handles before an installer can start.
        Task.WhenAll(workers).GetAwaiter().GetResult();
        lock (gate)
        {
            stopping = false;
            PausePending();
        }
    }

    public void Dispose()
    {
        PauseAll();
        client.Dispose();
        pluginClient?.Dispose();
        budget.Dispose();
    }
}
