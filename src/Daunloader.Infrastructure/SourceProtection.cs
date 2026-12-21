// Encrypts saved download links and ties each one to its queue entry.
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Daunloader.Infrastructure;

/// <summary>Keep resume links out of SQLite exports. Bind each value to its queue entry.</summary>
internal sealed class SourceProtection(UserPaths paths)
{
    internal const string Prefix = "protected:v1:";
    private readonly Lazy<byte[]> key = new(() => GetKey(paths.Root));
    // Progress saves reuse the Uri instance. Never keep the URL alive after its job is gone.
    private readonly ConditionalWeakTable<Uri, ProtectedSource> protectedSources = new();
    private sealed record ProtectedSource(string Id, string Value);

    internal string? Protect(string id, Uri? source)
    {
        if (source == null) return null;
        if (protectedSources.TryGetValue(source, out var cached) && cached.Id == id) return cached.Value;

        var plain = Encoding.UTF8.GetBytes(source.AbsoluteUri);
        try
        {
            var context = Encoding.UTF8.GetBytes(id);
            string value;
            if (OperatingSystem.IsWindows())
            {
                value = Prefix + Convert.ToBase64String(ProtectedData.Protect(plain, context, DataProtectionScope.CurrentUser));
            }
            else
            {
                using var cipher = new AesGcm(key.Value, 16);
                var data = new byte[28 + plain.Length];
                RandomNumberGenerator.Fill(data.AsSpan(0, 12));
                cipher.Encrypt(data.AsSpan(0, 12), plain, data.AsSpan(28), data.AsSpan(12, 16), context);
                value = Prefix + Convert.ToBase64String(data);
            }
            protectedSources.AddOrUpdate(source, new(id, value));
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal Uri? Read(string id, string value)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var data = Convert.FromBase64String(value[Prefix.Length..]);
            var context = Encoding.UTF8.GetBytes(id);
            byte[] plain;
            if (OperatingSystem.IsWindows())
                plain = ProtectedData.Unprotect(data, context, DataProtectionScope.CurrentUser);
            else
            {
                if (data.Length < 28) return null;
                using var cipher = new AesGcm(key.Value, 16);
                plain = new byte[data.Length - 28];
                cipher.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain, context);
            }
            try { return Uri.TryCreate(Encoding.UTF8.GetString(plain), UriKind.Absolute, out var url) ? url : null; }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    private static byte[] GetKey(string root)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path = Path.Combine(root, "resume.key");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (!File.Exists(path))
        {
            var bytes = RandomNumberGenerator.GetBytes(32);
            using var output = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = mode
            });
            output.Write(bytes);
            output.Flush(true);
            return bytes;
        }
        if (new FileInfo(path).LinkTarget != null || (File.GetUnixFileMode(path) & ~mode) != 0)
            throw new IOException("The resume key must be private.");
        var stored = SignedChannel.ReadLimited(path, 32);
        return stored.Length == 32 ? stored : throw new InvalidDataException("Invalid resume key.");
    }
}
