using System.IO.Enumeration;

namespace OccipLab.Connector.Processes;

/// <summary>Measures how much a folder holds, for the run's disk limit.</summary>
public static class DiskUsage
{
    /// <summary>
    /// True when the files under <paramref name="folder"/> add up to more than <paramref name="limitBytes"/>. Links (symlinks and junctions)
    /// are skipped, never followed, so a link to a large folder outside the run folder is not counted. The walk stops as soon as the sum
    /// passes the limit, and any entry that cannot be read counts as zero: a missing folder is simply empty.
    /// </summary>
    public static bool ExceedsLimit(string folder, long limitBytes)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return false;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };
            var files = new FileSystemEnumerable<long>(folder, static (ref FileSystemEntry entry) => entry.Length, options)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            };
            long total = 0;
            foreach (var length in files)
            {
                total += length;
                if (total > limitBytes)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
