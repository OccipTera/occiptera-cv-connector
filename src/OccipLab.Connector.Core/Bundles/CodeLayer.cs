using System.Security.Cryptography;
using System.Text;

namespace OccipLab.Connector.Bundles;

/// <summary>
/// Reads the code layer (design 10 section 5): <c>"FCL1" | nonce (12) | tag (16) | ciphertext</c>, AES-256-GCM, with the role, version and platform
/// as associated data so a code layer cannot be moved to another role, version or platform. The key arrives only inside an assignment and is
/// held in memory; the decrypted bytes (a gzip tar of compiled modules) go straight to <see cref="LayerExtractor"/> and are never written to disk undecrypted-by-name.
/// </summary>
public static class CodeLayer
{
    private static readonly byte[] Magic = "FCL1"u8.ToArray();
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;

    /// <summary>The largest code layer the format allows (it is encrypted in one piece).</summary>
    public const int MaxBytes = 256 * 1024 * 1024;

    public static byte[] Decrypt(ReadOnlySpan<byte> file, ReadOnlySpan<byte> key, string role, string version, string platform)
    {
        if (key.Length != KeyBytes)
        {
            throw new BundleInvalidException("the code key is not 32 bytes");
        }

        var header = Magic.Length + NonceBytes + TagBytes;
        if (file.Length < header || file.Length > MaxBytes + header || !file[..Magic.Length].SequenceEqual(Magic))
        {
            throw new BundleInvalidException("the code layer is not a code layer");
        }

        var nonce = file.Slice(Magic.Length, NonceBytes);
        var tag = file.Slice(Magic.Length + NonceBytes, TagBytes);
        var cipher = file[header..];
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain, Encoding.ASCII.GetBytes($"FCL1|{role}|{version}|{platform}"));
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new BundleInvalidException("the code layer does not decrypt with this key for this role, version and platform");
        }

        return plain;
    }

    /// <summary>The 32-byte key from the base64 text the assignment carries.</summary>
    public static byte[] ParseKey(string base64)
    {
        try
        {
            var key = Convert.FromBase64String(base64.Trim());
            return key.Length == KeyBytes ? key : throw new BundleInvalidException("the code key is not 32 bytes");
        }
        catch (FormatException)
        {
            throw new BundleInvalidException("the code key is not base64");
        }
    }
}
