using System.Formats.Tar;
using System.IO.Compression;

namespace OccipLab.Connector.Bundles;

/// <summary>
/// Unpacks a layer (a gzip-compressed tar, design 10 section 4) into a folder, refusing everything that could write outside it or plant something
/// that is not plain content: links, devices, absolute or backslash names, <c>..</c> segments, repeated names, and more data than the manifest said.
/// Anything refused deletes what was unpacked so far: a half-unpacked layer is never left to be used.
/// </summary>
public static class LayerExtractor
{
    /// <summary>The most files a layer may hold (PyTorch's own layer has tens of thousands).</summary>
    public const int MaxEntries = 200_000;

    /// <summary>Unpack <paramref name="archive"/> into <paramref name="destination"/> (created if missing). <paramref name="maxBytes"/> bounds the unpacked size.</summary>
    public static async Task ExtractAsync(Stream archive, string destination, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var root = Path.GetFullPath(destination);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
        {
            // A layer goes into a new folder: a refusal deletes the folder, which must never be someone else's content.
            throw new InvalidOperationException("the destination of a layer must be a new folder");
        }

        Directory.CreateDirectory(root);
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long written = 0;
        try
        {
            await using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
            await using var tar = new TarReader(gzip, leaveOpen: true);
            TarEntry? entry;
            while ((entry = await tar.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false)) is not null)
            {
                if (seen.Count >= MaxEntries)
                {
                    throw new BundleInvalidException("a layer holds too many entries");
                }

                var name = entry.Name.TrimEnd('/');
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory))
                {
                    throw new BundleInvalidException("a layer holds something that is not a file or a folder");
                }

                if (name.Length == 0 || name.StartsWith('/') || name.Contains('\\', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal)
                    || name.Split('/').Any(part => part is ".." or "." or "" ) || (name.Length >= 2 && name[1] == ':'))
                {
                    throw new BundleInvalidException("a layer holds an unsafe name");
                }

                var target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                {
                    throw new BundleInvalidException("a layer entry leaves its folder");
                }

                if (!seen.Add(name))
                {
                    throw new BundleInvalidException("a layer names the same entry twice");
                }

                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                written += entry.Length;
                if (written > maxBytes)
                {
                    throw new BundleInvalidException("a layer unpacks to more than it should");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                if (entry.DataStream is { } data)
                {
                    await data.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (BundleInvalidException)
        {
            DeleteQuietly(root);
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException or EndOfStreamException or UnauthorizedAccessException)
        {
            DeleteQuietly(root);
            throw new BundleInvalidException("a layer cannot be unpacked");
        }
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: the caller treats the layer as invalid and never uses the folder.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
