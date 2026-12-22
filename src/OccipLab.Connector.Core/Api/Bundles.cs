namespace OccipLab.Connector.Api;

/// <summary>
/// One layer of a bundle as the API lists it (02 section 4): its digest and size from the signed manifest, and a 30-minute signed link
/// to the private blob store. The link is a secret in the same sense as a token: it is never logged, and a 403 or 401 from the blob
/// host on a link that was valid means it has expired, so the route is asked again for fresh links.
/// </summary>
public sealed record BundleLayerLink(string Name, string Kind, string Sha256, long SizeBytes, string Url);

/// <summary>A signed link to one file in the private blob store.</summary>
public sealed record SignedLink(string Url);

/// <summary>
/// The answer of <c>GET /connector/v1/bundles/{role}</c> (02 section 4): which version the server expects, the digest of the manifest
/// it will serve, and the signed links to the manifest, its signature and every layer. The links expire; <see cref="ExpiresAt"/> is
/// when the server says they do.
/// </summary>
public sealed record BundleLinks(
    string Role, string Version, string Platform, string ManifestSha256, SignedLink Manifest, SignedLink Signature,
    IReadOnlyList<BundleLayerLink> Layers, DateTimeOffset ExpiresAt);

/// <summary>Where the connector gets a bundle's links from: the API (02 section 4), or a test's own store.</summary>
public interface IBundleSource
{
    /// <summary>The links for a role and platform, or null when no bundle is published for them (HTTP 404).</summary>
    Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken);
}
