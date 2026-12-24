namespace OccipLab.Connector.Runtime.Native;

/// <summary>One layer of a verified manifest and whether this machine already holds it.</summary>
/// <param name="Sha256">The layer's digest.</param>
/// <param name="Kind">The layer's kind (base, role or code).</param>
/// <param name="SizeBytes">The layer's size in bytes.</param>
/// <param name="Present">True when the layer is here, verified.</param>
/// <param name="PartialBytes">For a layer that is not here, the bytes a download would resume from.</param>
public sealed record LayerPresence(string Sha256, string Kind, long SizeBytes, bool Present, long PartialBytes);

/// <summary>What a machine holds of one runtime (a role at a version), from its verified manifest.</summary>
public sealed record BundlePresence(string Role, string Version, IReadOnlyList<LayerPresence> Layers)
{
    /// <summary>The bytes of the layers that are not here, over all of them (what a download has to bring).</summary>
    public long TotalMissingBytes => Layers.Where(l => !l.Present).Sum(l => l.SizeBytes);

    /// <summary>The bytes already on disk for those layers (resumable parts).</summary>
    public long PartialBytes => Layers.Where(l => !l.Present).Sum(l => l.PartialBytes);

    public bool IsReady => Layers.All(l => l.Present);
}

/// <summary>How far a download is, counted over the layers that are actually missing.</summary>
/// <param name="DoneBytes">The bytes of those layers that are on disk.</param>
/// <param name="TotalBytes">The bytes of those layers.</param>
public readonly record struct BundleProgress(long DoneBytes, long TotalBytes);

/// <summary>
/// What the download manager needs of the native runtime: look at a runtime without downloading it, fetch it with byte progress, and delete the
/// unfinished parts of layers. Plain .NET types only, so the Linux service uses the same manager.
/// </summary>
public interface IRuntimeBundles
{
    /// <summary>Gets and verifies the manifest of a role at a version (once, then cached) and says which of its layers are on this machine.</summary>
    Task<BundlePresence> GetPresenceAsync(string role, string version, CancellationToken cancellationToken);

    /// <summary>Makes the runtime present and verified, downloading only the layers that are missing, reporting the bytes of those.</summary>
    Task FetchAsync(string role, string version, IProgress<BundleProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Deletes the unfinished <c>.part</c> files (and checkpoints) of the given layers. A finished, verified layer is never touched.</summary>
    void DeleteUnfinished(IEnumerable<string> layerSha256);
}
