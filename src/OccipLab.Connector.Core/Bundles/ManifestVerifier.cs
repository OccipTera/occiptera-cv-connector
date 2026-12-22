using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using OccipLab.Connector.Api;

namespace OccipLab.Connector.Bundles;

/// <summary>A bundle that cannot be trusted: a wrong signature, a wrong digest, a version too old, a layer that is not what it says.</summary>
public sealed class BundleInvalidException(string message) : Exception(message);

/// <summary>
/// Verifies a bundle manifest before anything in it is believed. The scheme (06 section 4): the release signing key signs the exact bytes of the manifest
/// file with ECDSA over P-256 and SHA-256 (a DER signature, which is what Python's <c>cryptography</c> produces); the connector holds the matching
/// public keys. Verification comes first and parsing second, so a tampered manifest is never parsed.
/// </summary>
public sealed partial class ManifestVerifier
{
    private const int MaxLayers = 16;
    private const int MaxManifestBytes = 256 * 1024;
    private readonly IReadOnlyList<byte[]> _trustedPublicKeys;

    /// <param name="trustedPublicKeys">SubjectPublicKeyInfo (DER) of every release key the connector accepts: the current one and the one being rotated in.</param>
    public ManifestVerifier(IReadOnlyList<byte[]> trustedPublicKeys)
    {
        ArgumentNullException.ThrowIfNull(trustedPublicKeys);
        _trustedPublicKeys = trustedPublicKeys;
    }

    [GeneratedRegex("^[a-f0-9]{64}$")]
    private static partial Regex Sha256Hex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex SafeLayerName();

    // The worker is started as "python -m {entryModule}": only a dotted Python module name can be there, never an option or a path.
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$")]
    private static partial Regex EntryModuleName();

    /// <summary>
    /// The verified manifest, or <see cref="BundleInvalidException"/>.
    /// </summary>
    /// <param name="manifestBytes">The manifest file exactly as served.</param>
    /// <param name="signature">The detached signature over those bytes.</param>
    /// <param name="expectedManifestSha256">The digest the assignment named: the manifest must be the very one the server meant.</param>
    /// <param name="role">The role the assignment named.</param>
    /// <param name="minimumVersion">The version the server last asked for; an older bundle is refused.</param>
    /// <param name="platform">This machine's platform, for example <c>win-x64</c>.</param>
    public BundleManifest Verify(
        ReadOnlySpan<byte> manifestBytes, ReadOnlySpan<byte> signature, string expectedManifestSha256, string role, string minimumVersion,
        string platform)
    {
        if (manifestBytes.IsEmpty || manifestBytes.Length > MaxManifestBytes)
        {
            throw new BundleInvalidException("the manifest has an unreasonable size");
        }

        if (!Convert.ToHexStringLower(SHA256.HashData(manifestBytes)).Equals(expectedManifestSha256, StringComparison.Ordinal))
        {
            throw new BundleInvalidException("the manifest is not the one the assignment named");
        }

        if (!SignatureIsValid(manifestBytes, signature))
        {
            throw new BundleInvalidException("the manifest's signature is not valid");
        }

        BundleManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BundleManifest>(manifestBytes, Json.Options);
        }
        catch (JsonException)
        {
            throw new BundleInvalidException("the manifest cannot be read");
        }

        if (manifest is null)
        {
            throw new BundleInvalidException("the manifest is empty");
        }

        CheckContents(manifest, role, minimumVersion, platform);
        return manifest;
    }

    private bool SignatureIsValid(ReadOnlySpan<byte> manifestBytes, ReadOnlySpan<byte> signature)
    {
        if (signature.IsEmpty)
        {
            return false;
        }

        foreach (var key in _trustedPublicKeys)
        {
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(key, out _);
                if (ecdsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                {
                    return true;
                }
            }
            catch (CryptographicException)
            {
                // A malformed signature or key is simply not a valid signature.
            }
        }

        return false;
    }

    private static void CheckContents(BundleManifest manifest, string role, string minimumVersion, string platform)
    {
        if (!string.Equals(manifest.Role, role, StringComparison.Ordinal))
        {
            throw new BundleInvalidException("the manifest is for another role");
        }

        if (!string.Equals(manifest.Platform, platform, StringComparison.Ordinal))
        {
            throw new BundleInvalidException("the manifest is for another platform");
        }

        // The version's own digit check comes from the comparison: an unparseable version is older than any minimum.
        if (ManifestVersion.Compare(manifest.Version, minimumVersion) < 0)
        {
            throw new BundleInvalidException("the bundle is older than the version the server asked for");
        }

        if (!EntryModuleName().IsMatch(manifest.EntryModule))
        {
            throw new BundleInvalidException("the entry module is not a module name");
        }

        if (manifest.Layers.Count is 0 or > MaxLayers)
        {
            throw new BundleInvalidException("the manifest lists an unreasonable number of layers");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codeLayers = 0;
        foreach (var layer in manifest.Layers)
        {
            if (!SafeLayerName().IsMatch(layer.Name) || !names.Add(layer.Name))
            {
                throw new BundleInvalidException("a layer has an unsafe or repeated name");
            }

            if (!LayerKinds.IsKnown(layer.Kind) || !Sha256Hex().IsMatch(layer.Sha256) || layer.SizeBytes <= 0)
            {
                throw new BundleInvalidException("a layer is malformed");
            }

            if (layer.Kind == LayerKinds.Code)
            {
                codeLayers++;
            }
        }

        if (codeLayers != 1)
        {
            throw new BundleInvalidException("a bundle carries exactly one code layer");
        }
    }
}
