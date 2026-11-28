using System.Diagnostics;

namespace FoundryConnector.Tray;

/// <summary>
/// What the tray may hand to the shell. Anything that comes from outside the tray (the service's answer, a configured address) is checked
/// first: a web address must be https, and the log folder must be a local folder that exists, never a network path or a program.
/// </summary>
public static class SafeLaunch
{
    public static bool IsHttpsAddress(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0;

    public static bool IsLocalFolder(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal) && Directory.Exists(path);

    public static void OpenAddress(string? address)
    {
        if (IsHttpsAddress(address))
        {
            Process.Start(new ProcessStartInfo(address!) { UseShellExecute = true });
        }
    }

    public static void OpenFolder(string? folder)
    {
        if (IsLocalFolder(folder))
        {
            Process.Start(new ProcessStartInfo(folder!) { UseShellExecute = true });
        }
    }
}
