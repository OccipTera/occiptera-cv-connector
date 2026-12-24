using OccipLab.Connector.Legacy;

namespace OccipLab.Connector.Cli.Legacy;

/// <summary>What <c>doctor</c> says when the earlier install's data folder is still on the machine.</summary>
public static class LegacyLeftover
{
    /// <summary>The line to print, or null when there is no such folder. A link counts as present: it is still there to be removed.</summary>
    public static string? Describe(string? programData = null)
    {
        var root = LegacyInstall.DataRoot(programData);
        var present = Directory.Exists(root) || File.Exists(root) || IsDanglingLink(root);
        return present
            ? $"Earlier install: its data folder {root} is still here. Run `occiplab-connector cleanup-legacy` as an administrator to remove it."
            : null;
    }

    private static bool IsDanglingLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
