using System.Security.Cryptography;

namespace OccipLab.Connector.Bundles;

/// <summary>
/// Checks a downloaded layer against the manifest's digest and size. A layer's digest is checked once, when it has been downloaded and before
/// it is unpacked (hashing a 3 GB layer takes 10 to 20 seconds); a layer that fails is deleted so it can never be used (04 section 6).
/// </summary>
public static class LayerVerifier
{
    public static async Task VerifyFileAsync(string path, BundleLayer layer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layer);
        FileInfo info = new(path);
        if (!info.Exists || info.Length != layer.SizeBytes)
        {
            Discard(path);
            throw new BundleInvalidException("a downloaded layer is not the size the manifest says");
        }

        string actual;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
        {
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        }

        if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(actual), System.Text.Encoding.ASCII.GetBytes(layer.Sha256)))
        {
            Discard(path);
            throw new BundleInvalidException("a downloaded layer does not match its digest");
        }
    }

    private static void Discard(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort: the caller already treats the bundle as invalid and will not use the file.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
