using OccipLab.Connector.Bundles;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Runtime.Native;

/// <summary>
/// The layers a machine holds, once each by their digest (04 section 6): <c>{sha256}.part</c> while a download is going,
/// <c>{sha256}</c> once it has been verified and unpacked. A layer is unpacked into a new <c>{sha256}.tmp</c> folder and renamed over
/// <c>{sha256}</c>, so a crash leaves a <c>.tmp</c> or <c>.part</c> that start-up removes, never a half-unpacked folder that could be used.
/// The code layer is never unpacked here: it is encrypted and per run, so it is downloaded and verified only. A layer that no manifest
/// lists any more is not deleted here; that is later work.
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
    private static bool IsGrantable(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (info.Name.EndsWith(".tmp", StringComparison.Ordinal) || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            var marker = Path.Combine(folder, MarkerName);
            if (!File.Exists(marker))
            {
                return false;
            }

            var digest = File.ReadAllText(marker).Trim();
            return digest.Length > FolderNameLength && digest.StartsWith(info.Name, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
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
            // A folder whose marker names this digest is the layer, verified and unpacked when it was made. A folder of the same short name that is
            // not this layer is refused rather than used or overwritten.
            var marker = Path.Combine(folderPath, MarkerName);
            if (File.Exists(marker) && string.Equals(File.ReadAllText(marker).Trim(), layer.Sha256, StringComparison.Ordinal))
            {
                _runnerAccess?.GrantLayer(folderPath); // a layer made before the capability existed (idempotent)
                return;
            }

            throw new BundleInvalidException("a different layer already uses this layer's folder name");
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
}
