// Checks each archive entry’s path and size before writing it to disk.
using System.IO.Hashing;

namespace Daunloader.Infrastructure;

public sealed record ArchiveProgress(string Phase, long Bytes, long Total, int Entries);

// Decoders only supply data. All formats share the same path, size and publication policy.
internal sealed class ExtractionWriter(string root, long limit, IProgress<ArchiveProgress>? progress, bool large, CancellationToken token)
{
    public const int MaxEntries = 10000;
    private readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] buffer = new byte[131072];
    private long written;
    private long nextSpaceCheck;
    private long lastReport = long.MinValue;
    public long Total { get; set; }

    public void Report(string phase, long bytes, long total, bool force = false)
    {
        var now = Environment.TickCount64;
        if (force || now >= lastReport + 80)
        {
            progress?.Report(new(phase, bytes, total, seen.Count));
            lastReport = now;
        }
    }

    public void Write(string? key, bool directory, long size, Func<Stream> open, uint? expected = null)
    {
        token.ThrowIfCancellationRequested();
        var name = (key ?? "").Replace('\\', '/');
        if (name.StartsWith("./", StringComparison.Ordinal))
        {
            name = name[2..];
        }

        if (directory)
        {
            name = name.TrimEnd('/');
        }

        if (size > limit - written || Total > limit)
        {
            throw new IOException(!large && limit == ArchiveExtractor.MaxSize ? ArchiveExtractor.SafetyLimit : ArchiveExtractor.NoSpace);
        }

        if (size < 0 || directory && size != 0 || seen.Count >= MaxEntries
            || !seen.Add(name) || name.Length > 2048 || name.Split('/').Any(s => !ArchiveExtractor.SafeSegment(s)))
        {
            throw new InvalidDataException("Unsafe or oversized archive entry.");
        }

        var path = Path.GetFullPath(Path.Combine(root, name));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Unsafe or oversized archive entry.");
        }

        Directory.CreateDirectory(directory ? path : Path.GetDirectoryName(path)!);
        if (directory)
        {
            return;
        }

        using var source = open();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var crc = expected.HasValue ? new Crc32() : null;
        int read;
        while ((read = source.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            size -= read;
            if (size < 0)
            {
                throw new InvalidDataException("Unexpected entry size.");
            }

            if (written >= nextSpaceCheck)
            {
                var remaining = ArchiveExtractor.Budget(ArchiveExtractor.Available(root), true);
                if (Math.Max(size + read, Total - written) > remaining)
                {
                    throw new IOException(ArchiveExtractor.NoSpace);
                }
                nextSpaceCheck = written + Math.Min(16L << 20, remaining);
            }

            crc?.Append(buffer.AsSpan(0, read));
            output.Write(buffer, 0, read);
            written += read;
            Report("Extracting", written, Total, written == read);
        }

        if (size != 0 || crc?.GetCurrentHashAsUInt32() != expected)
        {
            throw new InvalidDataException("Archive integrity check failed.");
        }
    }

    public void Complete()
    {
        if (seen.Count == 0 || Total > 0 && written != Total)
        {
            throw new InvalidDataException("Incomplete archive.");
        }

        Report("Finishing", written, written, true);
        token.ThrowIfCancellationRequested();
    }
}
