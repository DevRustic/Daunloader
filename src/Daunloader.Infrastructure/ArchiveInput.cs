// Checks archive volumes and lets readers seek across split files.
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace Daunloader.Infrastructure;

// A seekable view of a byte-split ZIP or 7z. RAR uses the separate volume streams.
internal sealed class ArchiveInput : Stream
{
    private readonly List<FileStream> parts = [];
    private readonly List<long> offsets = [];
    private long length;
    public IReadOnlyList<Stream> Parts => parts;
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => true;
    public override long Length => length;
    public override long Position { get; set; }

    public static ArchiveInput Open(ArchiveSet set, CancellationToken token)
    {
        var input = new ArchiveInput();
        try
        {
            foreach (var job in set.Files)
            {
                token.ThrowIfCancellationRequested();
                var info = new FileInfo(job.FilePath);
                if (info.LinkTarget != null || info.Length != job.BytesReceived || info.Length <= 0)
                {
                    throw new InvalidDataException("Archive has changed.");
                }

                var stream = info.OpenRead();
                input.parts.Add(stream);
                input.offsets.Add(input.length);
                input.length = checked(input.length + stream.Length);
            }

            input.CheckHeaders(set.Kind);
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    public void Verify(ArchiveSet set, Action<long> report, CancellationToken token)
    {
        long done = 0;
        var buffer = new byte[131072];
        foreach (var (index, stream) in parts.Index())
        {
            if (set.Files[index].Sha256 is { } expected)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                stream.Position = 0;
                int count;
                while ((count = stream.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, count);
                    done += count;
                    report(done);
                }

                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Archive has changed.");
                }
            }

            stream.Position = 0;
        }

        Position = 0;
    }

    private void CheckHeaders(ArchiveKind kind)
    {
        Span<byte> header = stackalloc byte[32];
        header.Clear();
        ReadExactly(header[..(int)Math.Min(Length, header.Length)]);
        Position = 0;
        var valid = kind switch
        {
            ArchiveKind.Zip => header.StartsWith("PK\x03\x04"u8) || header.StartsWith("PK\x05\x06"u8),
            ArchiveKind.SevenZip => header.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]),
            ArchiveKind.Rar => header.StartsWith("Rar!\x1A\x07"u8),
            ArchiveKind.TarGZip => header.StartsWith((ReadOnlySpan<byte>)[0x1f, 0x8b]),
            ArchiveKind.TarXz => header.StartsWith((ReadOnlySpan<byte>)[0xfd, 0x37, 0x7a, 0x58, 0x5a, 0]),
            ArchiveKind.TarBZip2 => header.StartsWith("BZh"u8),
            _ => Length >= 512 && SharpCompress.Archives.Tar.TarArchive.IsTarFile(this)
        };
        Position = 0;
        if (!valid)
        {
            throw new InvalidDataException("Wrong signature.");
        }

        if (kind == ArchiveKind.Rar)
        {
            for (var i = 0; i < parts.Count; i++)
            {
                CheckRarVolume(parts[i], i, parts.Count);
            }
        }
        else if (kind == ArchiveKind.SevenZip)
        {
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(header[12..]);
            var size = BinaryPrimitives.ReadUInt64LittleEndian(header[20..]);
            if (Length < 32 || Crc32.HashToUInt32(header[12..]) != BinaryPrimitives.ReadUInt32LittleEndian(header[8..])
                || offset > (ulong)(Length - 32) || size != (ulong)(Length - 32) - offset)
            {
                throw new InvalidDataException("Incomplete archive.");
            }
        }
        else if (kind == ArchiveKind.Zip)
        {
            var tail = new byte[Math.Min(Length, 65557)];
            Position = Length - tail.Length;
            ReadExactly(tail);
            Position = 0;
            var end = tail.AsSpan().LastIndexOf("PK\x05\x06"u8);
            if (end < 0 || end + 22 > tail.Length ||
                end + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 20)) != tail.Length)
            {
                throw new InvalidDataException("Incomplete archive.");
            }

            // An independent ZIP appended as a part points to a directory relative to
            // its own start. In a byte-split ZIP the directory spans the combined input.
            var size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
            if (parts.Count > 1 && size != uint.MaxValue && offset != uint.MaxValue &&
                (long)offset + size != Length - tail.Length + end &&
                !(end >= 20 && tail.AsSpan(end - 20).StartsWith("PK\x06\x07"u8)))
            {
                throw new InvalidDataException("Incomplete archive.");
            }
        }
    }

    // A volume boundary can fall between complete files. Check the end marker as well
    // as the decoder's per-entry split flags, so a missing final volume cannot look complete.
    private static void CheckRarVolume(FileStream stream, int index, int count)
    {
        Span<byte> start = stackalloc byte[64];
        start = start[..(int)Math.Min(stream.Length, start.Length)];
        stream.Position = 0;
        stream.ReadExactly(start);
        if (start.Length < 16 || !start.StartsWith("Rar!\x1A\x07"u8) || start[6] > 1)
        {
            throw new InvalidDataException("Wrong signature.");
        }

        var rar5 = start[6] == 1;
        var encryptedHeader = rar5 ? CheckRar5Index(start[12..], index, count) : (start[10] & 0x80) != 0;
        if (!encryptedHeader)
        {
            Span<byte> tail = stackalloc byte[64];
            tail = tail[..(int)Math.Min(stream.Length, tail.Length)];
            stream.Position = stream.Length - tail.Length;
            stream.ReadExactly(tail);
            bool? more = null;
            if (rar5 && tail[^4] == 3 && tail[^3] == 5 &&
                Crc32.HashToUInt32(tail[^4..]) == BinaryPrimitives.ReadUInt32LittleEndian(tail[^8..]))
            {
                more = (tail[^1] & 1) != 0;
            }
            else if (!rar5)
            {
                for (var n = 7; n <= tail.Length; n++)
                {
                    var block = tail[^n..];
                    if (block[2] == 0x7b && BinaryPrimitives.ReadUInt16LittleEndian(block[5..]) == n &&
                        (ushort)Crc32.HashToUInt32(block[2..]) == BinaryPrimitives.ReadUInt16LittleEndian(block))
                    {
                        more = (block[3] & 1) != 0;
                        break;
                    }
                }
            }

            if (more != (index + 1 < count) && (more.HasValue || count > 1 || rar5 || (start[10] & 1) != 0))
            {
                throw new InvalidDataException("Incomplete archive.");
            }
        }

        stream.Position = 0;
    }

    // The main RAR5 header stores a zero-based index. The first volume can omit it.
    private static bool CheckRar5Index(ReadOnlySpan<byte> header, int index, int count)
    {
        var cursor = 0;
        ReadNumber(header, ref cursor); // header length
        var type = ReadNumber(header, ref cursor);
        if (type == 4)
        {
            return true; // the decoder needs a password before it can check the volumes
        }

        var flags = ReadNumber(header, ref cursor);
        if ((flags & 1) != 0)
        {
            ReadNumber(header, ref cursor); // extra area size
        }

        var archiveFlags = ReadNumber(header, ref cursor);
        var volume = (archiveFlags & 2) != 0 ? ReadNumber(header, ref cursor) : 0;
        if (type != 1 || volume != index || count > 1 && (archiveFlags & 1) == 0)
        {
            throw new InvalidDataException("Incomplete archive.");
        }

        return false;
    }

    private static int ReadNumber(ReadOnlySpan<byte> header, ref int cursor)
    {
        var number = 0;
        for (var shift = 0; shift < 28 && cursor < header.Length; shift += 7)
        {
            var next = header[cursor++];
            number |= (next & 127) << shift;
            if (next < 128)
            {
                return number;
            }
        }

        throw new InvalidDataException("Invalid volume header.");
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (Position < 0)
        {
            throw new InvalidDataException("Invalid stream offset.");
        }

        if (Position >= Length || buffer.IsEmpty)
        {
            return 0;
        }

        var index = offsets.BinarySearch(Position);
        index = index < 0 ? ~index - 1 : index;
        var part = parts[index];
        part.Position = Position - offsets[index];
        var read = part.Read(buffer);
        Position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        return Position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var stream in parts)
            {
                stream.Dispose();
            }
        }

        base.Dispose(disposing);
    }
}
