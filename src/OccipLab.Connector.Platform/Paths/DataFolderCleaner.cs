using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Paths;

/// <summary>
/// What an uninstall leaves of the data folder (04 section 2a): the credential, the configuration, the caches, the models, the downloaded layers
/// and the run folders go; the logs stay, so a support question after an uninstall can still be answered. Only the folder's own children are
/// removed, a link is removed as a link (never followed), and a child that is in use is skipped rather than failing the uninstall.
/// </summary>
public static class DataFolderCleaner
{
    /// <summary>Returns how many children could not be removed.</summary>
    public static int RemoveAllButLogs(IPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!Directory.Exists(paths.Data))
        {
            return 0;
        }

        var logs = Path.GetFullPath(paths.Logs).TrimEnd(Path.DirectorySeparatorChar);
        var skipped = 0;
        foreach (var child in new DirectoryInfo(paths.Data).EnumerateFileSystemInfos())
        {
            if (string.Equals(child.FullName.TrimEnd(Path.DirectorySeparatorChar), logs, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (child.LinkTarget is not null || child is FileInfo)
                {
                    child.Delete(); // a link goes, its target stays
                }
                else
                {
                    ((DirectoryInfo)child).Delete(recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }

        return skipped;
    }

    /// <summary>
    /// Removes the whole tree at <paramref name="root"/>, logs and the root itself included. Every entry that is a reparse point (a symbolic link or a
    /// junction, tested by its attribute, not only by a link target) is removed as a link and never followed, so what it points at is not touched; a root
    /// that is itself a link goes alone. Read-only files are made writable first. Returns how many entries could not be removed (0 when it is all gone).
    /// </summary>
    public static int RemoveAll(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(root);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return TryRemoveLink(root, attributes) ? 0 : 1;
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            return TryRemoveFile(root) ? 0 : 1;
        }

        return RemoveTree(new DirectoryInfo(root));
    }

    /// <summary>Removes the entry only when it is a link (read again just now): the link goes, what it points at is never touched and nothing is walked.
    /// A real folder or file, for example one swapped in for the link a moment ago, is refused and left. False when the link is still there or was refused.</summary>
    public static bool RemoveLinkOnly(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0 && TryRemoveLink(path, attributes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes one entry without following it: a link is removed as a link, a file is deleted, a folder only when it is empty. False when it is still there.</summary>
    public static bool RemoveEntry(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return TryRemoveLink(path, attributes);
        }

        return (attributes & FileAttributes.Directory) != 0 ? TryRemoveEmptyFolder(path) : TryRemoveFile(path);
    }

    private static int RemoveTree(DirectoryInfo folder)
    {
        var left = 0;
        List<FileSystemInfo> children;
        try
        {
            children = folder.EnumerateFileSystemInfos().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1;
        }

        foreach (var child in children)
        {
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                left += TryRemoveLink(child.FullName, child.Attributes) ? 0 : 1;
            }
            else if ((child.Attributes & FileAttributes.Directory) != 0)
            {
                left += RemoveTree((DirectoryInfo)child);
            }
            else
            {
                left += TryRemoveFile(child.FullName) ? 0 : 1;
            }
        }

        return left == 0 && !TryRemoveEmptyFolder(folder.FullName) ? 1 : left;
    }

    private static bool TryRemoveLink(string path, FileAttributes attributes)
    {
        try
        {
            if ((attributes & FileAttributes.Directory) != 0)
            {
                Directory.Delete(path, recursive: false); // removes the link itself
            }
            else
            {
                File.Delete(path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryRemoveFile(string path)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryRemoveEmptyFolder(string path)
    {
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly); // a read-only folder cannot be deleted
            Directory.Delete(path, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
