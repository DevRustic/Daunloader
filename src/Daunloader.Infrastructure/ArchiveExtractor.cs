// Chooses the archive reader and checks available space before extraction.
using System.IO.Compression;
using System.Runtime.InteropServices;
using Daunloader.Core;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using SharpCompress.Readers;
using SharpZip = SharpCompress.Archives.Zip.ZipArchive;

namespace Daunloader.Infrastructure;

public static class ArchiveExtractor
{
    internal const long MaxSize = 32L << 30;
    internal const string NoSpace = "Insufficient space (1 GiB reserve)";
    internal const string SafetyLimit = "32 GiB limit - use Extract to…";
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out long available, IntPtr total, IntPtr free);

    // Query the destination directory itself. Its containing volume can differ from the drive root.
    internal static long? Available(string directory)
    {
        var parent = new DirectoryInfo(directory);
        while (parent != null && !parent.Exists) parent = parent.Parent;
        if (parent == null) return null;
        if (OperatingSystem.IsWindows())
            return GetDiskFreeSpaceExW(Path.EndsInDirectorySeparator(parent.FullName) ? parent.FullName : parent.FullName + Path.DirectorySeparatorChar,
                out var available, IntPtr.Zero, IntPtr.Zero) ? available : null;
        return new DriveInfo(parent.FullName).AvailableFreeSpace;
    }

    internal static long Budget(long? available, bool large)
    {
        if (available == null) throw new IOException("Cannot check free space");
        if (available <= 1L << 30) throw new IOException(NoSpace);
        return Math.Min(available.Value - (1L << 30), large ? long.MaxValue : MaxSize);
    }
    public const string Locked = DownloadJob.PasswordRequired;
    public const string Rejected = "Password or data invalid";

    public static bool CanExtract(IReadOnlyList<DownloadJob> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return ArchiveSets.Plan(files) is [{ Problem: null } set] && files.SequenceEqual(set.Files);
    }

    public static ArchiveSet Inspect(ArchiveSet set, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.Problem != null)
        {
            return set;
        }

        try
        {
            using var input = ArchiveInput.Open(set, token);
            return set;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            return set with { Problem = Reason(ex, set.Kind) };
        }
    }

    public static string Reason(Exception error, ArchiveKind kind) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => "File or folder missing",
        IOException { Message: "Destination exists." } => "Folder exists",
        InvalidDataException { Message: "Archive has changed." } => "Archive changed",
        InvalidDataException { Message: "Archive integrity check failed." } => "CRC mismatch",
        InvalidDataException { Message: "Unsafe or oversized archive entry." } => "Unsafe or too large",
        IOException { Message: NoSpace or SafetyLimit or "Cannot check free space" } => error.Message,
        InvalidDataException { Message: "Incomplete archive." } => "Missing or damaged part",
        InvalidDataException { Message: Locked or Rejected } => error.Message,
        InvalidDataException when kind == ArchiveKind.Zip => "Invalid ZIP or parts",
        InvalidDataException => "Invalid archive or parts",
        UnauthorizedAccessException => "Access denied",
        _ => "Check folder or space"
    };

    public static string Extract(IReadOnlyList<DownloadJob> files, string destination, CancellationToken token,
        string? password = null, IProgress<ArchiveProgress>? progress = null, bool large = false)
    {
        if (ArchiveSets.Plan(files) is not [{ Problem: null } set] || !files.SequenceEqual(set.Files))
        {
            throw new InvalidDataException("Incomplete archive.");
        }

        token.ThrowIfCancellationRequested();
        var limit = Budget(Available(destination), large);
        var target = Path.Combine(destination, set.Folder);
        if (Path.Exists(target))
        {
            throw new IOException("Destination exists.");
        }

        using var input = ArchiveInput.Open(set, token);

        var staging = Path.GetFullPath(Path.Combine(destination, ".daunloader-" + Guid.NewGuid().ToString("N")));
        var output = new ExtractionWriter(staging, limit, progress, large, token);
        output.Report("Verifying", 0, input.Length, true);
        input.Verify(set, bytes => output.Report("Verifying", bytes, input.Length), token);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(staging);
        try
        {
            output.Report("Reading archive", 0, 0, true);
            Decode(set.Kind, input, output, password, limit, token);
            output.Complete();
            Directory.Move(staging, target);
            return target;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    internal static bool SafeSegment(string name)
    {
        var stem = name.Split('.')[0].Trim().ToUpperInvariant();
        return name.Length is > 0 and <= 200 && !name.EndsWith('.') && !name.EndsWith(' ')
            && !name.Any(c => "/\\:*?\"<>|".Contains(c) || char.IsControl(c))
            && stem is not ("CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                || stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    private static void Decode(ArchiveKind kind, ArchiveInput input, ExtractionWriter output,
        string? password, long limit, CancellationToken token)
    {
        var options = new ReaderOptions { Password = password, LeaveStreamOpen = true };
        try
        {
            if (kind == ArchiveKind.Zip)
            {
                ReadZip(input, output, options, token);
            }
            else if (kind is ArchiveKind.SevenZip or ArchiveKind.Rar)
            {
                ReadSolid(kind, input, output, options, token);
            }
            else
            {
                TarDecoder.Read(kind, input, output, limit, token);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidDataException(password == null ? Locked : Rejected, ex);
        }
        catch (IncompleteArchiveException ex)
        {
            throw new InvalidDataException("Incomplete archive.", ex);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or UnauthorizedAccessException)
            && (ex is not IOException || ex is EndOfStreamException))
        {
            // Decoder-specific malformed input exceptions must not escape the desktop dispatcher.
            if (password != null && ex.Message is not ("Unsafe or oversized archive entry."))
            {
                throw new InvalidDataException(Rejected, ex);
            }

            if (ex is InvalidDataException)
            {
                throw;
            }

            throw new InvalidDataException("Invalid archive.", ex);
        }
    }

    private static void ReadZip(ArchiveInput input, ExtractionWriter output, ReaderOptions options, CancellationToken token)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is 0 or > ExtractionWriter.MaxEntries)
        {
            throw new InvalidDataException("Unsafe or oversized archive entry.");
        }

        var encrypted = zip.Entries.Any(e => e.IsEncrypted);
        if (encrypted && options.Password == null)
        {
            throw new InvalidDataException(Locked);
        }

        output.Total = zip.Entries.Sum(e => e.Length);
        input.Position = 0;
        using var protectedZip = encrypted ? SharpZip.OpenArchive(input, options) : null;
        var entries = protectedZip?.Entries.ToArray();
        foreach (var (i, entry) in zip.Entries.Index())
        {
            token.ThrowIfCancellationRequested();
            var kind = (entry.ExternalAttributes >> 12) & 15;
            if (kind is not (0 or 4 or 8) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("Unsafe or oversized archive entry.");
            }

            // WinZip AES AE-2 records carry an authentication code instead of a CRC.
            output.Write(entry.FullName, entry.Name.Length == 0, entry.Length,
                entry.IsEncrypted ? entries![i].OpenEntryStream : entry.Open,
                entry.IsEncrypted && entry.Crc32 == 0 ? null : entry.Crc32);
        }
    }

    private static void ReadSolid(ArchiveKind kind, ArchiveInput input, ExtractionWriter output,
        ReaderOptions options, CancellationToken token)
    {
        using var archive = kind == ArchiveKind.Rar
            ? RarArchive.OpenArchive(input.Parts, options)
            : SevenZipArchive.OpenArchive(input, options);
        var entries = archive.Entries.Take(ExtractionWriter.MaxEntries + 1).ToArray();
        if (entries.Length > ExtractionWriter.MaxEntries)
        {
            throw new InvalidDataException("Unsafe or oversized archive entry.");
        }

        if (entries.Length == 0 || entries.Any(e => !e.IsComplete))
        {
            throw new InvalidDataException("Incomplete archive.");
        }

        if (kind == ArchiveKind.Rar)
        {
            var volumes = archive.Volumes.Cast<RarVolume>().ToArray();
            if (volumes.Length != input.Parts.Count || volumes.Length > 1 &&
                volumes.Where((v, i) => !v.IsMultiVolume || v.IsFirstVolume != (i == 0)).Any())
            {
                throw new InvalidDataException("Incomplete archive.");
            }
        }

        if (options.Password == null && entries.Any(e => e.IsEncrypted))
        {
            throw new InvalidDataException(Locked);
        }

        output.Total = entries.Sum(e => e.Size);
        if (kind == ArchiveKind.Rar && !archive.IsSolid)
        {
            foreach (var file in entries)
            {
                WriteEntry(file, file.OpenEntryStream);
            }

            return;
        }

        using var reader = archive.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            WriteEntry(reader.Entry!, reader.OpenEntryStream);
        }

        void WriteEntry(IEntry entry, Func<Stream> open)
        {
            token.ThrowIfCancellationRequested();
            if (entry.LinkTarget != null || entry is RarEntry { IsRedir: true }
                || kind == ArchiveKind.SevenZip && ((entry.Attrib.GetValueOrDefault() & (int)FileAttributes.ReparsePoint) != 0
                    || (entry.Attrib.GetValueOrDefault() >> 28 & 15) is not (0 or 4 or 8)))
            {
                throw new InvalidDataException("Unsafe or oversized archive entry.");
            }

            output.Write(entry.Key, entry.IsDirectory, entry.Size, open,
                kind == ArchiveKind.SevenZip && entry.Crc != 0 ? (uint)entry.Crc : null);
        }
    }
}
