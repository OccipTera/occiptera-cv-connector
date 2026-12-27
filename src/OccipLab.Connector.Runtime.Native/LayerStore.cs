using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Runtime.Native;

/// <summary>
/// The layers a machine holds, once each by their digest (04 section 6): <c>{sha256}.part</c> while a download is going,
/// <c>{sha256}</c> once it has been verified and unpacked. A layer is unpacked into a new <c>{sha256}.tmp</c> folder and renamed over
/// <c>{sha256}</c>, so a crash leaves a <c>.tmp</c> or <c>.part</c> that start-up removes, never a half-unpacked folder that could be used.
/// The code layer is never unpacked here: it is encrypted and per run, so it is downloaded and verified only. After a download,
/// <see cref="SweepAsync"/> removes the layers no current manifest lists and no run is using — the marker file first, then the folder —
/// and keeps the cache within the configured limit by dropping the oldest layers that are only in the grace window. A layer a manifest
/// lists, a run is using, or that is still in the grace window is never deleted; a layer whose delete fails is left without its marker,
/// so <see cref="IsPresent"/> says false and start-up's <see cref="RemoveLeftovers"/> clears it.
/// </summary>
public sealed class LayerStore
{
    /// <summary>How many characters of a layer's digest name its folder. PyTorch's base layer holds paths of about 200 characters, and Windows refuses
    /// a path over 260 unless long paths are switched on, so the folder name is short (12 characters: the layers root plus this is about 50). The
    /// full digest is kept in a marker file inside the folder, and a folder counts as the layer only when its marker says so.</summary>
    public const int FolderNameLength = 12;

    private const string MarkerName = ".layer-sha256";

    /// <summary>The folder a base or role layer is unpacked into.</summary>
    public static string FolderFor(string layersRoot, string sha256) => Path.Combine(layersRoot, sha256[..FolderNameLength]);

    private readonly LayerDownloader _downloader;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    private readonly IRunnerAccess? _runnerAccess;

    /// <param name="runnerAccess">Windows only: gives the external-runner capability read and execute on each unpacked layer (#311); null elsewhere.</param>
    public LayerStore(LayerDownloader downloader, IRunnerAccess? runnerAccess = null)
    {
        _downloader = downloader;
        _runnerAccess = runnerAccess;
    }

    /// <summary>A real layer folder: not a <c>.tmp</c> folder, not a reparse point (a link could point the entry elsewhere), and its marker names a digest that starts with the folder's name.</summary>
    private static bool IsGrantable(string folder) => MarkerDigest(folder) is not null;

    /// <summary>
    /// The full digest a layer folder's marker names, or null when the folder is not a layer: a <c>.tmp</c> folder, a reparse point (a link could
    /// point the entry elsewhere), a folder with no marker, or a marker that does not name a digest longer than the folder's name and starting
    /// with it. The same test <see cref="GrantExisting"/> uses, so a folder the sweep treats as a layer is one the runner gets access to.
    /// </summary>
    private static string? MarkerDigest(string folder) => InspectMarker(folder).Digest;

    /// <summary>What a folder's marker says: a valid digest, no marker, a marker that is not a layer's (wrong content, a reparse point, a <c>.tmp</c> folder), or one that could not be read right now.</summary>
    private enum MarkerState { Valid, Absent, Invalid, Unreadable }

    private static bool IsDigest(string value)
    {
        return value.Length == 64 && IsHexLower(value);
    }

    private static (MarkerState State, string? Digest) InspectMarker(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (info.Name.EndsWith(".tmp", StringComparison.Ordinal) || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return (MarkerState.Invalid, null);
            }

            var marker = Path.Combine(folder, MarkerName);
            if (!File.Exists(marker))
            {
                return (MarkerState.Absent, null);
            }

            // The marker's digest is used as a lock key and matched against the manifests, so only 64 lowercase hex characters starting with the folder's name count.
            var digest = File.ReadAllText(marker).Trim();
            return IsDigest(digest) && digest.StartsWith(info.Name, StringComparison.Ordinal) ? (MarkerState.Valid, digest) : (MarkerState.Invalid, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (MarkerState.Unreadable, null);
        }
    }

    /// <summary>
    /// Gives the runner capability its read access on every unpacked layer already here (a layer folder is one with a marker; <c>.tmp</c> folders and
    /// the code layer's <c>.fcl</c> files are not). Runs at start-up and is idempotent. Returns how many layers could not be set.
    /// </summary>
    public int GrantExisting(string layersRoot)
    {
        ArgumentNullException.ThrowIfNull(layersRoot);
        if (_runnerAccess is null || !Directory.Exists(layersRoot))
        {
            return 0;
        }

        var failed = 0;
        foreach (var folder in Directory.EnumerateDirectories(layersRoot))
        {
            if (!IsGrantable(folder))
            {
                continue;
            }

            if (!_runnerAccess.GrantLayer(folder))
            {
                failed++;
            }
        }

        return failed;
    }

    /// <summary>
    /// Makes sure <paramref name="layer"/> is present: unpacked at <c>{sha256}</c> for base and role layers, verified at
    /// <c>{sha256}.fcl</c> for the code layer. A layer that is already there is not touched.
    /// </summary>
    public async Task EnsureAsync(
        string layersRoot, BundleLayer layer, Func<Task<string>> freshUrl, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layersRoot);
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(freshUrl);

        // Two runtimes can download at once and share a layer (the base layer serves both roles): one lock per digest, so the second waits,
        // finds the layer present and moves on, instead of both writing the same part file.
        var gate = _locks.GetOrAdd(layer.Sha256, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLockedAsync(layersRoot, layer, freshUrl, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task EnsureLockedAsync(
        string layersRoot, BundleLayer layer, Func<Task<string>> freshUrl, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(layersRoot);
        var partPath = Path.Combine(layersRoot, layer.Sha256 + ".part");
        var finalPath = Path.Combine(layersRoot, layer.Sha256); // the code layer's file; an unpacked layer's folder is FolderFor
        var folderPath = FolderFor(layersRoot, layer.Sha256);
        var tmpPath = folderPath + ".tmp";

        if (layer.Kind == LayerKinds.Code)
        {
            // The code layer is encrypted and per run: it is downloaded and verified only, never unpacked into the store.
            if (File.Exists(finalPath + ".fcl"))
            {
                return;
            }

            await _downloader.DownloadAsync(partPath, layer, freshUrl, progress, cancellationToken).ConfigureAwait(false);
            MoveTo(partPath, finalPath + ".fcl");
            return;
        }

        if (Directory.Exists(folderPath))
        {
            // A link in the layer's place is never used or followed.
            if (IsReparsePoint(folderPath))
            {
                throw new BundleInvalidException("a different layer already uses this layer's folder name");
            }

            var (state, digest) = InspectMarker(folderPath);
            if (state == MarkerState.Valid && string.Equals(digest, layer.Sha256, StringComparison.Ordinal))
            {
                // A folder whose marker names this digest is the layer, verified and unpacked when it was made.
                _runnerAccess?.GrantLayer(folderPath); // a layer made before the capability existed (idempotent)
                return;
            }

            if (state != MarkerState.Absent)
            {
                // A folder of the same short name that is another layer (or whose marker is unreadable) is refused rather than used or overwritten.
                throw new BundleInvalidException("a different layer already uses this layer's folder name");
            }

            // No marker: a sweep's delete that failed halfway, or a crash. It is not a layer (IsPresent says false), so it is removed and the layer is fetched again.
            Directory.Delete(folderPath, recursive: true);
        }

        await _downloader.DownloadAsync(partPath, layer, freshUrl, progress, cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(tmpPath))
        {
            // A crash left a half-unpacked folder: it is not a layer and must not be used.
            Directory.Delete(tmpPath, recursive: true);
        }

        await using (var stream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
        {
            await LayerExtractor.ExtractAsync(stream, tmpPath, layer.SizeBytes * 100, cancellationToken).ConfigureAwait(false);
        }

        // The layer is verified and unpacked: the runner capability may read it. This is before the marker, so a layer that counts as present has it;
        // a layer that failed verification never gets here. A failure to set it leaves the runner nothing to read (it fails closed), not the layer unusable.
        _runnerAccess?.GrantLayer(tmpPath);

        // The marker goes in before the folder is renamed into place, so a folder that exists always has its marker.
        await File.WriteAllTextAsync(Path.Combine(tmpPath, MarkerName), layer.Sha256, cancellationToken).ConfigureAwait(false);
        MoveTo(tmpPath, folderPath);
        File.Delete(partPath);
    }

    /// <summary>
    /// Whether <paramref name="layer"/> is already here: its folder with a marker naming its digest, or for the code layer its verified <c>.fcl</c> file.
    /// Nothing is downloaded or changed.
    /// </summary>
    public static bool IsPresent(string layersRoot, BundleLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layersRoot);
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.Kind == LayerKinds.Code)
        {
            return File.Exists(Path.Combine(layersRoot, layer.Sha256 + ".fcl"));
        }

        var marker = Path.Combine(FolderFor(layersRoot, layer.Sha256), MarkerName);
        try
        {
            return File.Exists(marker) && string.Equals(File.ReadAllText(marker).Trim(), layer.Sha256, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The bytes of an unfinished layer that a download would resume from: what its checkpoint vouches for (or the file's length without one), at most the layer's size.</summary>
    public static long PartialBytes(string layersRoot, BundleLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layersRoot);
        ArgumentNullException.ThrowIfNull(layer);
        var part = new FileInfo(Path.Combine(layersRoot, layer.Sha256 + ".part"));
        if (!part.Exists)
        {
            return 0;
        }

        var vouched = LayerDownloader.ReadCheckpoint(part.FullName) ?? part.Length;
        return Math.Min(Math.Min(vouched, part.Length), layer.SizeBytes);
    }

    /// <summary>Deletes an unfinished layer's <c>.part</c> and its checkpoint. A finished, verified layer is never touched.</summary>
    public static void DeleteUnfinished(string layersRoot, string sha256)
    {
        ArgumentNullException.ThrowIfNull(layersRoot);
        ArgumentNullException.ThrowIfNull(sha256);
        var part = Path.Combine(layersRoot, sha256 + ".part");
        DeleteQuietly(part);
        DeleteQuietly(LayerDownloader.CheckpointPath(part));
    }

    /// <summary>
    /// Removes what a crash left behind under <paramref name="layersRoot"/>: <c>.tmp</c> folders, and <c>.part</c> files that have no checkpoint. A part
    /// with a checkpoint is kept (cut back to the bytes the checkpoint vouches for) so a download resumes from it; a checkpoint with no part goes.
    /// </summary>
    public static void RemoveLeftovers(string layersRoot)
    {
        if (!Directory.Exists(layersRoot))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(layersRoot, "*.part").ToList())
        {
            var vouched = LayerDownloader.ReadCheckpoint(file);
            if (vouched is null)
            {
                DeleteQuietly(file);
                DeleteQuietly(LayerDownloader.CheckpointPath(file));
                continue;
            }

            var length = new FileInfo(file).Length;
            var keep = Math.Min(vouched.Value, length);
            LayerDownloader.TruncateTo(file, keep);
            if (keep != vouched.Value)
            {
                LayerDownloader.WriteCheckpoint(file, keep);
            }
        }

        foreach (var orphan in Directory.EnumerateFiles(layersRoot, "*.part.ok").ToList())
        {
            if (!File.Exists(orphan[..^".ok".Length]))
            {
                DeleteQuietly(orphan);
            }
        }

        foreach (var folder in Directory.EnumerateDirectories(layersRoot, "*.tmp"))
        {
            DeleteFolderQuietly(folder);
        }

        // A sweep deletes a layer's marker before its folder, so a folder deletion that failed halfway leaves a folder named by twelve hex
        // characters with no marker (or a marker that is not a digest): not a layer (IsPresent says false), and safe to remove. A folder that still has its marker is a layer.
        foreach (var folder in Directory.EnumerateDirectories(layersRoot))
        {
            var name = Path.GetFileName(folder);
            if (name.Length == FolderNameLength && IsHexLower(name) && !IsReparsePoint(folder)
                && InspectMarker(folder).State is MarkerState.Absent or MarkerState.Invalid)
            {
                // A marker that could not be read right now (Unreadable) is not "no marker": that folder is left for the next start.
                DeleteFolderQuietly(folder);
            }
        }
    }

    private static void MoveTo(string from, string to)
    {
        if (Directory.Exists(from))
        {
            if (Directory.Exists(to))
            {
                Directory.Delete(to, recursive: true);
            }

            Directory.Move(from, to);
        }
        else
        {
            if (File.Exists(to))
            {
                File.Delete(to);
            }

            File.Move(from, to);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteFolderQuietly(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Removes the layers no current manifest lists and no run is using, and keeps the cache within <paramref name="maxBytes"/>.
    /// A candidate is a direct child of <paramref name="layersRoot"/> that is a layer: a folder named by twelve characters of a digest with a
    /// matching marker, or a <c>{sha256}.fcl</c> code file. Everything else — <c>.part</c> files, checkpoints, <c>.tmp</c> folders, the role
    /// record files, reparse points — is never touched. A digest the manifests list or a run is using is never deleted; every other candidate
    /// outside the grace window is; and when the cache is still over the limit, the grace-window candidates go oldest first until it is not.
    /// A layer is deleted marker first, then folder, under its per-digest download lock; a layer whose lock is held or whose delete fails is
    /// counted and skipped, never thrown. No path is logged or put in an exception message.
    /// </summary>
    /// <param name="isProtected">Asked for a digest just before it is deleted, under its lock: true skips it (a run or a fetch took it since the pass began).</param>
    /// <param name="maxBytes">At most this many bytes of layer cache to keep; zero or less means no limit.</param>
    public async Task<SweepResult> SweepAsync(
        string layersRoot, IReadOnlySet<string> listed, IReadOnlySet<string> inUse, IReadOnlySet<string> grace,
        long maxBytes, CancellationToken cancellationToken, Func<string, bool>? isProtected = null)
    {
        ArgumentNullException.ThrowIfNull(layersRoot);
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(inUse);
        ArgumentNullException.ThrowIfNull(grace);

        if (!Directory.Exists(layersRoot))
        {
            return new SweepResult(0, 0, 0);
        }

        var candidates = CollectCandidates(layersRoot);

        // Rules 1 and 2: a digest a manifest lists or a run is using is never deleted; every other candidate outside the grace window is.
        var deletable = candidates.Where(c => !listed.Contains(c.Digest) && !inUse.Contains(c.Digest) && !grace.Contains(c.Digest)).ToList();
        var inGrace = candidates.Where(c => grace.Contains(c.Digest) && !listed.Contains(c.Digest) && !inUse.Contains(c.Digest)).ToList();

        var deleted = 0;
        var skipped = 0;
        var gone = new HashSet<SweepCandidate>();

        foreach (var candidate in deletable)
        {
            if (await DeleteLayerAsync(candidate, isProtected, cancellationToken).ConfigureAwait(false))
            {
                deleted++;
                gone.Add(candidate);
            }
            else
            {
                skipped++;
            }
        }

        // Rule 3: the sizes (and so the walk of every layer folder) are computed only when a grace candidate could be deleted.
        var remaining = 0L;
        if (inGrace.Count > 0 || maxBytes > 0)
        {
            foreach (var candidate in candidates)
            {
                candidate.Size = candidate.IsFolder ? FolderSize(candidate.Path) : FileSize(candidate.Path);
                candidate.LastWriteUtc = LastWriteUtcOf(candidate);
            }

            remaining = candidates.Where(c => !gone.Contains(c)).Sum(c => c.Size);
            if (maxBytes > 0 && remaining > maxBytes)
            {
                foreach (var candidate in inGrace.OrderBy(c => c.LastWriteUtc).ThenBy(c => c.Digest, StringComparer.Ordinal))
                {
                    if (remaining <= maxBytes)
                    {
                        break;
                    }

                    if (await DeleteLayerAsync(candidate, isProtected, cancellationToken).ConfigureAwait(false))
                    {
                        deleted++;
                        remaining -= candidate.Size;
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }
        }

        return new SweepResult(deleted, remaining, skipped);
    }

    /// <summary>The direct children of <paramref name="layersRoot"/> that are layers: a layer folder with a valid marker, or a <c>{sha256}.fcl</c> code file.</summary>
    private static List<SweepCandidate> CollectCandidates(string layersRoot)
    {
        var candidates = new List<SweepCandidate>();
        foreach (var folder in Directory.EnumerateDirectories(layersRoot))
        {
            var digest = MarkerDigest(folder);
            if (digest is not null)
            {
                candidates.Add(new SweepCandidate(digest, folder, isFolder: true));
            }
        }

        foreach (var file in Directory.EnumerateFiles(layersRoot))
        {
            var name = Path.GetFileName(file);
            if (!name.EndsWith(".fcl", StringComparison.Ordinal) || name.Length != 64 + ".fcl".Length)
            {
                continue;
            }

            var digest = name[..64];
            if (!IsHexLower(digest))
            {
                continue;
            }

            try
            {
                if (new FileInfo(file).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            candidates.Add(new SweepCandidate(digest, file, isFolder: false));
        }

        return candidates;
    }

    /// <summary>
    /// Deletes one layer under its per-digest download lock: the marker first, then the folder (or just the file for a code layer). Returns false
    /// when the lock is held or the delete fails with an IO or access error, so the caller counts it as skipped and moves on; a cancelled token throws.
    /// </summary>
    private async Task<bool> DeleteLayerAsync(SweepCandidate candidate, Func<string, bool>? isProtected, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(candidate.Digest, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            if (isProtected is not null && isProtected(candidate.Digest))
            {
                return false;
            }

            if (candidate.IsFolder)
            {
                // The folder could have become a reparse point (a link) since it was collected; never follow or delete one.
                var info = new DirectoryInfo(candidate.Path);
                if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }

                DeleteQuietly(Path.Combine(candidate.Path, MarkerName));
                Directory.Delete(candidate.Path, recursive: true);
            }
            else
            {
                File.Delete(candidate.Path);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The bytes a layer folder holds, summing its files without following any reparse point.</summary>
    private static long FolderSize(string folder)
    {
        var total = 0L;
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            DirectoryInfo info;
            try
            {
                info = new DirectoryInfo(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            try
            {
                foreach (var file in info.EnumerateFiles())
                {
                    try
                    {
                        if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            total += file.Length;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                foreach (var sub in info.EnumerateDirectories())
                {
                    try
                    {
                        if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            pending.Push(sub.FullName);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        return total;
    }

    private static long FileSize(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The age the sweep orders a layer by: its marker's last write for a folder, the file's last write for a code layer.</summary>
    private static DateTimeOffset LastWriteUtcOf(SweepCandidate candidate)
    {
        try
        {
            var path = candidate.IsFolder ? Path.Combine(candidate.Path, MarkerName) : candidate.Path;
            return new FileInfo(path).LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static bool IsHexLower(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsSafeRoleName(string role)
    {
        if (role.Length is 0 or > 64)
        {
            return false;
        }

        foreach (var c in role)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Writes the record of the layers a role's current manifest lists, as <c>{layersRoot}/{role}.listed</c>, atomically (a <c>.listed.tmp</c>
    /// written then moved over). Nothing is written for a role name that is not a safe file name. The record is what a restarted connector reads
    /// to know which layers to keep for that role.
    /// </summary>
    internal static void WriteListedRecord(string layersRoot, string role, string version, IReadOnlyList<string> digests)
    {
        if (!IsSafeRoleName(role))
        {
            return;
        }

        Directory.CreateDirectory(layersRoot);
        var path = Path.Combine(layersRoot, role + ".listed");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new ListedRecord(version, digests), Json.Options));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The record of a role's listed layers, or null when there is none (missing or unparseable): an unknown role.</summary>
    internal static ListedRecord? ReadListedRecord(string layersRoot, string role)
    {
        if (!IsSafeRoleName(role))
        {
            return null;
        }

        try
        {
            var path = Path.Combine(layersRoot, role + ".listed");
            if (!File.Exists(path))
            {
                return null;
            }

            var record = JsonSerializer.Deserialize<ListedRecord>(File.ReadAllText(path), Json.Options);
            return record is not null && record.Digests is not null ? record : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed class SweepCandidate(string digest, string path, bool isFolder)
    {
        public string Digest { get; } = digest;

        public string Path { get; } = path;

        public bool IsFolder { get; } = isFolder;

        public long Size { get; set; }

        public DateTimeOffset LastWriteUtc { get; set; }
    }
}

/// <summary>What one <see cref="LayerStore.SweepAsync"/> pass did: counts only, never a path.</summary>
public sealed record SweepResult(int Deleted, long RemainingBytes, int SkippedFailed);

/// <summary>The layers a role's current manifest lists, as written to <c>{role}.listed</c> next to the layers so a restart knows what to keep.</summary>
internal sealed record ListedRecord(string Version, IReadOnlyList<string> Digests);
