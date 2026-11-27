using FoundryConnector.Bundles;

namespace FoundryConnector.Runtime.Native;

/// <summary>
/// The layers a machine holds, once each by their digest (04 section 6): <c>{sha256}.part</c> while a download is going,
/// <c>{sha256}</c> once it has been verified and unpacked. A layer is unpacked into a new <c>{sha256}.tmp</c> folder and renamed over
/// <c>{sha256}</c>, so a crash leaves a <c>.tmp</c> or <c>.part</c> that start-up removes, never a half-unpacked folder that could be used.
/// The code layer is never unpacked here: it is encrypted and per run, so it is downloaded and verified only. A layer that no manifest
/// lists any more is not deleted here; that is later work.
/// </summary>
public sealed class LayerStore
{
    private readonly LayerDownloader _downloader;

    public LayerStore(LayerDownloader downloader)
    {
        _downloader = downloader;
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

        Directory.CreateDirectory(layersRoot);
        var partPath = Path.Combine(layersRoot, layer.Sha256 + ".part");
        var finalPath = Path.Combine(layersRoot, layer.Sha256);
        var tmpPath = Path.Combine(layersRoot, layer.Sha256 + ".tmp");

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

        if (Directory.Exists(finalPath))
        {
            // A folder that exists is a layer that is present: it was verified and unpacked when it was made.
            return;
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

        MoveTo(tmpPath, finalPath);
        File.Delete(partPath);
    }

    /// <summary>Removes what a crash left behind under <paramref name="layersRoot"/>: <c>.part</c> files and <c>.tmp</c> folders.</summary>
    public static void RemoveLeftovers(string layersRoot)
    {
        if (!Directory.Exists(layersRoot))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(layersRoot, "*.part"))
        {
            DeleteQuietly(file);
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
