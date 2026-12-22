namespace OccipLab.Connector.Cli.Host;

/// <summary>
/// What the machine has free right now, for the work loop's offer (Q35): free RAM and the free disk of the data folder. A test
/// gives the loop its own numbers through this interface.
/// </summary>
public interface IMachineMetrics
{
    int FreeRamMb { get; }

    int FreeDiskGb(string folder);
}

/// <summary>The real machine: the GC's view of free RAM and the drive of the folder the connector keeps its data in.</summary>
public sealed class MachineMetrics : IMachineMetrics
{
    public int FreeRamMb => (int)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024L * 1024));

    public int FreeDiskGb(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(folder);
            if (root is null || root.Length == 0)
            {
                return 0;
            }

            return (int)(new DriveInfo(root).AvailableFreeSpace / (1024L * 1024 * 1024));
        }
        catch (Exception)
        {
            // No readable drive (or no root): report nothing free rather than crash the loop.
            return 0;
        }
    }
}
