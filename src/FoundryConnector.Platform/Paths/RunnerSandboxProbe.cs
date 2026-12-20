using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FoundryConnector.Paths;

/// <summary>
/// Whether this Windows can run an external training runner in an AppContainer (#311): creates a throwaway AppContainer profile and deletes it
/// again. Never reports a path, a name or an error code; the answer is a yes or a no.
/// </summary>
public static partial class RunnerSandboxProbe
{
    private const int AlreadyExists = unchecked((int)0x800700B7);

    /// <summary>The line <c>doctor</c> prints.</summary>
    public static string Describe(bool available) =>
        available ? "Runner sandbox: AppContainer available" : "Runner sandbox: not available (external model families run in the cloud only)";

    public static bool IsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        return Probe();
    }

    [SupportedOSPlatform("windows")]
    private static bool Probe()
    {
        var name = "CVFoundry.Probe." + Guid.NewGuid().ToString("N")[..16];
        try
        {
            var created = CreateAppContainerProfile(name, name, name, IntPtr.Zero, 0, out var sid);
            if (created == AlreadyExists || created < 0)
            {
                return false;
            }

            try
            {
                return true;
            }
            finally
            {
                if (sid != IntPtr.Zero)
                {
                    FreeSid(sid);
                }

                DeleteAppContainerProfile(name);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return false;
        }
    }

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateAppContainerProfile(
        string name, string displayName, string description, IntPtr capabilities, uint capabilityCount, out IntPtr sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeleteAppContainerProfile(string name);

    [LibraryImport("advapi32.dll")]
    private static partial IntPtr FreeSid(IntPtr sid);
}
