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
}
