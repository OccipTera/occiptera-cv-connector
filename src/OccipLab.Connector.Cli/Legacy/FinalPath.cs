using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace OccipLab.Connector.Cli.Legacy;

/// <summary>The path Windows reports for an open handle, so a file opened by path can be checked to be the file that was meant, not a link's target.</summary>
[SupportedOSPlatform("windows")]
internal static partial class FinalPath
{
    public static string? Of(SafeFileHandle handle)
    {
        const int capacity = 1024;
        string path;
        unsafe
        {
            var buffer = stackalloc char[capacity];
            var length = GetFinalPathNameByHandleW(handle.DangerousGetHandle(), buffer, capacity, 0);
            if (length == 0 || length >= capacity)
            {
                return null;
            }

            path = new string(buffer, 0, (int)length);
        }

        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
        {
            return @"\\" + path[8..];
        }

        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(nint handle, char* path, uint length, uint flags);
}
