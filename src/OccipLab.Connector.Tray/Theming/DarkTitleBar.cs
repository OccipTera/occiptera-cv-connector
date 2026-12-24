using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OccipLab.Connector.Tray.Theming;

/// <summary>Switches a window's title bar between Windows' light and dark look (<c>DWMWA_USE_IMMERSIVE_DARK_MODE</c>).</summary>
internal static partial class DarkTitleBar
{
    private const int UseImmersiveDarkMode = 20;

    public static void Set(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var value = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref value, sizeof(int));
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
