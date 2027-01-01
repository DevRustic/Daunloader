// Defines the messages and size limits shared by the app and plugin workers.
using System.Buffers.Binary;
using System.Text.Json;
using Daunloader.PluginContracts;

namespace Daunloader.Hosting;

internal sealed record GameBatch(Core.Game[] Games, Dictionary<string, Uri> Covers);
internal sealed record PackageData(string Id, string Assembly, Dictionary<string, byte[]> Files, string[] Services);
[Flags]
internal enum SourceFeatures { None = 0, ImportListing = 1, FileList = 2, Workflow = 4, GameSearch = 8 }

internal sealed record Description(string Id, string Kind, PluginSetting[] Settings, string? Prefix = null,
    SourceFeatures Features = SourceFeatures.None, GameIndexInfo? Index = null)
{
    internal static Description ForSource(IDownloadSource source)
    {
        var features = SourceFeatures.None;
        if (source is IListingImporter) features |= SourceFeatures.ImportListing;
        if (source is IPackageSource and IFileListReader) features |= SourceFeatures.FileList;
        if (source is ISourceWorkflow) features |= SourceFeatures.Workflow;
        if (source is IGameSourceSearch) features |= SourceFeatures.GameSearch;
        return new(source.Id, source is IPackageSource ? "package" : "source", [.. source.Settings], Features: features);
    }
}

internal sealed record ServiceCall(string Id, string Operation, string Text);
internal sealed record WebRequest(string Url, string Method, Dictionary<string, string[]> Headers, byte[]? Data, string? ContentType);
internal sealed record WebResponse(int Status, Dictionary<string, string[]> Headers, byte[] Data, string? ContentType);
// Only bounded categories cross the process boundary. Provider messages can include private links.
internal enum ResolutionIssue { Unknown, BrowserRequired, NoLink, InvalidResponse, Network, Timeout, Denied, Dependency, WorkerStopped }

internal sealed class ResolutionException(ResolutionIssue issue, int? status = null, Exception? inner = null)
    : IOException("Could not resolve the file link.", inner)
{
    internal ResolutionIssue Issue { get; } = issue;
    internal int? Status { get; } = status;
}

internal sealed record Message(string Method, JsonElement Value)
{
    private const int Maximum = 24 << 20;

    internal T Get<T>() => Value.Deserialize<T>()!;

    internal PluginFailureException Failure()
    {
        var reason = Get<PluginFailure>();
        return new(Enum.IsDefined(reason) ? reason : PluginFailure.Unavailable);
    }

    internal static void Send(Stream stream, string method, object? value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new { Method = method, Value = value });
        if (data.Length > Maximum) throw new InvalidDataException();
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, data.Length);
        stream.Write(length);
        stream.Write(data);
        stream.Flush();
    }

    internal static Message Receive(Stream stream)
    {
        Span<byte> length = stackalloc byte[4];
        stream.ReadExactly(length);
        var count = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (count is < 1 or > Maximum) throw new InvalidDataException();
        var bytes = new byte[count];
        stream.ReadExactly(bytes);
        return JsonSerializer.Deserialize<Message>(bytes) ?? throw new InvalidDataException();
    }
}
