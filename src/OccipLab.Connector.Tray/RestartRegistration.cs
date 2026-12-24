using System.Runtime.InteropServices;

namespace OccipLab.Connector.Tray;

/// <summary>
/// Tells Windows' Restart Manager to start the tray again after it closed it. The installer's upgrade finds the tray running (its files are in use) and answers
/// "close and continue"; because the tray registered, Restart Manager brings it back when the upgrade ends, with no window and no argument.
/// </summary>
internal static partial class RestartRegistration
{
    /// <summary>The restart happens whatever ended the process (a crash, a hang, an update or a restart of Windows).</summary>
    internal const int AllReasons = 0;

    /// <summary>True when Windows accepted the registration; a refusal is not an error of the tray (it just does not come back by itself).</summary>
    internal static bool Register() => RegisterApplicationRestart(null, AllReasons) == 0;

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string? commandLine, int flags);
}
