namespace OccipLab.Connector.Processes;

/// <summary>Measures how much a folder holds, for the run's disk limit.</summary>
public static class DiskUsage
{
    /// <summary>
    /// True when the files under <paramref name="folder"/> add up to more than <paramref name="limitBytes"/>. Links (symlinks and junctions)
    /// are skipped, never followed, so a link to a large folder outside the run folder is not counted. The walk stops as soon as the sum
    /// passes the limit. A folder that cannot be read (deleted by the worker mid-walk, or refused) is skipped on its own: the bytes already
    /// counted are kept, so an error never discards the sum and never makes the check pass. A missing root is simply empty.
    /// The limit is advisory: only the files of this folder tree are measured (not alternate data streams, nor writes elsewhere).
    /// </summary>
    public static bool ExceedsLimit(string folder, long limitBytes) => ExceedsLimit(folder, limitBytes, null);

    /// <param name="beforeDirectory">Test seam: called with each directory just before it is listed.</param>
    internal static bool ExceedsLimit(string folder, long limitBytes, Action<string>? beforeDirectory)
    {
        long total = 0;
        var pending = new Stack<string>();
        try
        {
            if (!Directory.Exists(folder))
            {
                return false;
            }

            pending.Push(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                beforeDirectory?.Invoke(current);
                var info = new DirectoryInfo(current);
                foreach (var file in info.EnumerateFiles())
                {
                    try
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            continue;
                        }

                        total += file.Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // this file went away or is unreadable: it counts as zero, the rest of the folder still counts
                    }

                    if (total > limitBytes)
                    {
                        return true;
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
                // this folder could not be read (deleted mid-walk): skip it, keep the sum so far
            }

            if (total > limitBytes)
            {
                return true;
            }
        }

        return total > limitBytes;
    }
}
