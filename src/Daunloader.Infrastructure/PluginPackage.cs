// Takes a snapshot of plugin files and fingerprints their contents for approval.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Daunloader.Infrastructure;

/// <summary>Snapshot the managed files once so the bytes verified are the bytes loaded.</summary>
public sealed class PluginPackage
{
    internal const int Limit = 16 << 20;
    private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal);

    public PluginPackage(IReadOnlyDictionary<string, byte[]> contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, source) in contents.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var copy = source.ToArray();
            files.Add(name, copy);
            Append(hash, Encoding.UTF8.GetBytes(name));
            Append(hash, copy);
        }

        Fingerprint = Convert.ToHexString(hash.GetHashAndReset());
    }

    public string Fingerprint { get; }

    internal static PluginPackage FromFolder(string directory)
    {
        var remaining = Limit;
        var contents = new Dictionary<string, byte[]>();
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Select the build folder directly.");
        Read("manifest.json");
        using var stream = new MemoryStream(contents["manifest.json"], writable: false);
        // Validate every name before resolving any manifest-supplied path.
        var manifest = PluginLoader.ReadManifest(stream);
        foreach (var file in manifest.Dependencies.Prepend(manifest.EntryAssembly)) Read(file);
        return new PluginPackage(contents);

        void Read(string name)
        {
            var path = Path.Combine(directory, name);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked package files are not supported.");
            var bytes = SignedChannel.ReadLimited(path, remaining);
            remaining -= bytes.Length;
            contents.Add(name, bytes);
        }
    }

    internal byte[] ToArchive()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files)
            {
                using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    internal static PluginPackage FromArchive(byte[] bytes)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count is < 2 or > 32)
        {
            throw new InvalidDataException("Unexpected archive file count.");
        }

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var remaining = Limit;
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Length is 0 or > 128 || entry.FullName.Contains('/') || entry.FullName.Contains('\\') ||
                entry.FullName.Contains(':') || files.ContainsKey(entry.FullName) || entry.Length > remaining)
            {
                throw new InvalidDataException("Unsafe or oversized plugin package.");
            }

            using var stream = entry.Open();
            var content = new byte[(int)entry.Length];
            stream.ReadExactly(content);
            if (stream.ReadByte() != -1)
            {
                throw new InvalidDataException("Archive entry length mismatch.");
            }

            remaining -= content.Length;
            files.Add(entry.FullName, content);
        }

        return new PluginPackage(files);
    }

    internal Dictionary<string, byte[]> Snapshot() => files.ToDictionary();
    internal int Count => files.Count;
    internal Stream Open(string name) => files.TryGetValue(name, out var bytes)
        ? new MemoryStream(bytes, writable: false)
        : throw new InvalidDataException($"Missing package file '{name}'.");

    private static void Append(IncrementalHash hash, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, data.Length);
        hash.AppendData(length);
        hash.AppendData(data);
    }
}
