// Defines how providers expose settings, game information, download choices and file lists.
using System.Globalization;
using Daunloader.Core;

namespace Daunloader.PluginContracts;

public enum SettingKind { Text, Number, Toggle, Choice, Secret, Directory }

public sealed record PluginSetting(string Key, string Label, SettingKind Kind, string Default = "",
    bool Required = true, int Minimum = 0, int Maximum = 100, IReadOnlyList<string>? Choices = null)
{
    public bool Accepts(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return !Required;
        if (value.Length > 1024 || value.Any(char.IsControl)) return false;
        return Kind switch
        {
            SettingKind.Number => int.TryParse(value, CultureInfo.InvariantCulture, out var n) && n >= Minimum && n <= Maximum,
            SettingKind.Toggle => bool.TryParse(value, out _),
            SettingKind.Choice => Choices?.Contains(value) == true,
            SettingKind.Directory => Path.IsPathFullyQualified(value) && Directory.Exists(value),
            _ => true
        };
    }
}

public interface IProviderPlugin
{
    string Id { get; }
    IReadOnlyList<PluginSetting> Settings { get; }
    string? Validate(IReadOnlyDictionary<string, string> values);
    void Configure(IReadOnlyDictionary<string, string> values);
    Task TestAsync(CancellationToken cancellationToken);
}

public interface IGameProvider : IProviderPlugin
{
    string IdPrefix => Id.Split('.')[^1];
    Uri? CoverUrl(string? coverId) => null;
    Task<IReadOnlyList<Game>> SearchAsync(string query, bool suggestions, CancellationToken cancellationToken);
    Task<Game?> DetailsAsync(uint id, bool steam, CancellationToken cancellationToken);
    Task<IReadOnlyList<Game>> PopularAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Game>> WeekAsync(DateOnly start, CancellationToken cancellationToken);
}

public enum SourceAction { Page, Magnet, Download, Files, ImportListing, Workflow }

/// <summary>Static, local information for one source. Higher default priorities appear first.</summary>
public sealed record SourceInfo(string Key, string Label, string? IconPath = null, int Priority = 0);

public sealed record SourceOption(string Label, Uri Target, SourceAction Action)
{
    /// <summary>Expected host for a list of files. The original page URI stays intact.</summary>
    public string? FileHost { get; init; }
    public string? ActionId { get; init; }

    public static SourceOption Continue(string label, Uri page, string actionId) =>
        new(label, page, SourceAction.Workflow) { ActionId = actionId };
}

public sealed record FileListRequest(Uri Page, string Host, string? Links = null);

public interface IFileListReader
{
    Task<IReadOnlyList<SourceFile>> ReadFileListAsync(FileListRequest request, CancellationToken cancellationToken);
}

public enum FileListIssue { Unreadable, Unavailable, NeedsBrowser, NoMatchingLinks, MissingPart, TooLarge, InvalidFile }

/// <summary>Only a known reason crosses the worker boundary, never an exception message or a URL.</summary>
public sealed class FileListException(FileListIssue issue) : Exception
{
    public FileListIssue Issue { get; } = issue;
}

public sealed record SourceResult(string Title, Uri Target, SourceAction Action, string? Detail = null)
{
    public string SourceKey { get; init; } = "";
    public string? ActionId { get; init; }
    public IReadOnlyList<SourceOption> Alternatives { get; init; } = [];
}

/// <summary>Return choices only. The host validates the target and handles the user's selection.</summary>
public interface IDownloadSource : IProviderPlugin
{
    IReadOnlyList<SourceInfo> Sources => [];
    Task<IReadOnlyList<SourceResult>> SearchAsync(string title, CancellationToken cancellationToken);
}

/// <summary>Files with the same optional group are selected together. A null group is required.</summary>
public sealed record SourceFile(string Name, Uri Page, string? OptionalGroup = null, string? Sha256 = null);

public interface IPackageSource : IDownloadSource
{
    Task<IReadOnlyList<SourceFile>> FilesAsync(Uri mirror, CancellationToken cancellationToken);

    /// <summary>Resolve a stable file page just before each transfer. Never persist temporary links.</summary>
    Task<Uri> ResolveAsync(Uri page, CancellationToken cancellationToken);
}

public interface IListingImporter
{
    SourceResult ReadListing(string title, string html);
}

// Each provider can share an instance across its own requests to keep suggestions from crowding out details.
public sealed class RequestGate
{
    private readonly object sync = new();
    private long next, nextSuggestion;
    private static readonly SemaphoreSlim Active = new(6);

    public async Task<HttpResponseMessage> SendAsync(HttpClient client, Func<HttpRequestMessage> create,
        bool suggestion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(create);
        await Active.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                while (true)
                {
                    long wait;
                    lock (sync)
                    {
                        var now = Environment.TickCount64;
                        wait = (suggestion ? Math.Max(next, nextSuggestion) : next) - now;
                        if (wait <= 0)
                        {
                            next = now + 260;
                            if (suggestion) nextSuggestion = now + 600;
                            break;
                        }
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(wait), cancellationToken).ConfigureAwait(false);
                }
                using var request = create();
                var reply = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if ((int)reply.StatusCode != 429) return reply;
                var retry = reply.Headers.RetryAfter;
                var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(1);
                lock (sync)
                {
                    next = Math.Max(next, Environment.TickCount64 + (long)Math.Max(1000, delay.TotalMilliseconds));
                }
                if (attempt != 0 || delay.TotalSeconds > 5) return reply;
                reply.Dispose();
            }
        }
        finally { Active.Release(); }
    }

    // Keep the original SDK getter callable by installed binaries until their next update.
    [Obsolete("Share a RequestGate instance within your provider.")]
    public static RequestGate Igdb { get; } = new();
}
