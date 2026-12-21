// Reads plain and compressed tar archives while limiting the total decompressed size.
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.IO.Hashing;
using SharpCompress.Compressors.BZip2;
using XZStream = SharpCompress.Compressors.Xz.XZStream;

namespace Daunloader.Infrastructure;

internal static class TarDecoder
{
    public static void Read(ArchiveKind kind, ArchiveInput input, ExtractionWriter output, long limit, CancellationToken token)
    {
        using Stream decoded = kind switch
        {
            ArchiveKind.TarGZip => new GZipStream(input, CompressionMode.Decompress, leaveOpen: true),
            ArchiveKind.TarBZip2 => BZip2Stream.Create(input, SharpCompress.Compressors.CompressionMode.Decompress,
                decompressConcatenated: true, leaveOpen: true),
            ArchiveKind.TarXz => new XZStream(input),
            _ => input
        };

        // Limit padding, extended headers and the end of the stream as well as the extracted files.
        using var tar = new LimitedStream(decoded, limit + 32 * 1024 * 1024, kind == ArchiveKind.TarGZip, token);
        using var reader = new TarReader(tar, leaveOpen: true);
        var count = 0;
        long lastEntryEnd = 0;
        while (reader.GetNextEntry() is { } entry)
        {
            if (++count > ExtractionWriter.MaxEntries || entry.EntryType is not
                (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                throw new InvalidDataException("Unsafe or oversized archive entry.");
            }

            var directory = entry.EntryType == TarEntryType.Directory;
            if (directory && entry.Name is "./" or ".")
            {
                continue;
            }

            output.Write(entry.Name, directory, entry.Length, () => entry.DataStream ?? Stream.Null);
            lastEntryEnd = (tar.Position + 511) / 512 * 512;
        }

        // Consume the codec trailer even if TarReader stopped at the first empty block.
        var buffer = new byte[8192];
        int read;
        while ((read = tar.Read(buffer)) > 0)
        {
            if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0))
            {
                throw new InvalidDataException("Unexpected data after TAR.");
            }
        }

        if (tar.Position % 512 != 0 || tar.Position - lastEntryEnd < 1024)
        {
            throw new InvalidDataException("Incomplete archive.");
        }

        if (kind == ArchiveKind.TarGZip)
        {
            Span<byte> footer = stackalloc byte[8];
            input.Position = input.Length - footer.Length;
            input.ReadExactly(footer);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != tar.Checksum ||
                BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) != (uint)tar.Position)
            {
                throw new InvalidDataException("Archive integrity check failed.");
            }
        }
    }

    private sealed class LimitedStream(Stream source, long limit, bool checksum, CancellationToken token) : Stream
    {
        private readonly Crc32? crc = checksum ? new() : null;
        private long position;
        public uint? Checksum => crc?.GetCurrentHashAsUInt32();
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            var read = source.Read(buffer);
            position += read;
            if (position > limit)
            {
                throw new InvalidDataException("Unsafe or oversized archive entry.");
            }

            crc?.Append(buffer[..read]);
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
