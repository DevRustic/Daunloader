using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Daunloader.PluginContracts;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace Daunloader.Plugins.FitGirl;

/// <summary>Read PrivateBin v2 shares with the key supplied in the original link.</summary>
internal static class PrivateBin
{
    // The authenticated JSON must match JSON.stringify, including literal '+' in Base64.
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const int Limit = 2 << 20;

    internal static string Read(string response, string fragment)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            var envelope = document.RootElement;
            if (envelope.TryGetProperty("status", out var status) && status.GetInt32() != 0)
                throw new FileListException(FileListIssue.Unavailable);
            var data = envelope.GetProperty("adata");
            var spec = data[0];
            if (envelope.GetProperty("v").GetInt32() != 2 || spec.GetArrayLength() != 8 ||
                spec[2].GetInt32() is < 10000 or > 1000000 || spec[3].GetInt32() != 256 || spec[4].GetInt32() != 128 ||
                spec[5].GetString() != "aes" || spec[6].GetString() != "gcm" || spec[7].GetString() is not ("zlib" or "none"))
                throw new FileListException(FileListIssue.Unreadable);

            var iv = spec[0].GetBytesFromBase64();
            var salt = spec[1].GetBytesFromBase64();
            var payload = envelope.GetProperty("ct").GetBytesFromBase64();
            if (iv.Length is not (12 or 16) || salt.Length != 8 || payload.Length < 16)
                throw new FileListException(FileListIssue.Unreadable);

            var secret = DecodeFragment(fragment);
            var key = new byte[32];
            var plaintext = new byte[payload.Length - 16];
            try
            {
                Rfc2898DeriveBytes.Pbkdf2(secret, salt, key, spec[2].GetInt32(), HashAlgorithmName.SHA256);
                // PrivateBin normally uses a 16-byte IV, which .NET's AesGcm does not accept.
                var cipher = new GcmBlockCipher(new AesEngine());
                cipher.Init(false, new AeadParameters(new KeyParameter(key), 128, iv, JsonSerializer.SerializeToUtf8Bytes(data, Compact)));
                var count = cipher.ProcessBytes(payload, 0, payload.Length, plaintext, 0);
                cipher.DoFinal(plaintext, count);
                using var body = JsonDocument.Parse(spec[7].GetString() == "none" ? plaintext : Inflate(plaintext));
                return body.RootElement.GetProperty("paste").GetString() ?? throw new FileListException(FileListIssue.Unreadable);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException
            or IndexOutOfRangeException or ArgumentException or CryptoException or InvalidDataException)
        {
            throw new FileListException(FileListIssue.Unreadable);
        }
    }

    private static byte[] DecodeFragment(string fragment)
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        if (fragment.Length is < 2 or > 45 || fragment[0] != '#') throw new FileListException(FileListIssue.Unreadable);
        var value = BigInteger.Zero;
        foreach (var c in fragment.AsSpan(1))
        {
            var digit = alphabet.IndexOf(c);
            if (digit < 0) throw new FileListException(FileListIssue.Unreadable);
            value = value * 58 + digit;
        }
        var key = new byte[32];
        var length = value.GetByteCount(isUnsigned: true);
        if (length > key.Length || !value.TryWriteBytes(key.AsSpan(key.Length - length), out _, isUnsigned: true, isBigEndian: true))
            throw new FileListException(FileListIssue.Unreadable);
        return key;
    }

    private static byte[] Inflate(byte[] bytes)
    {
        using var input = new MemoryStream(bytes);
        using Stream decoder = bytes is [0x78, var flag, ..] && (0x7800 + flag) % 31 == 0
            ? new ZLibStream(input, CompressionMode.Decompress)
            : new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = decoder.Read(buffer)) > 0)
        {
            if (output.Length + count > Limit) throw new FileListException(FileListIssue.TooLarge);
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
