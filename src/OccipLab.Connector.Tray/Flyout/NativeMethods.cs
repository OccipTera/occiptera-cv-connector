using System.Reflection;
using System.Runtime.InteropServices;

namespace OccipLab.Connector.Tray.Flyout;

/// <summary>The few Win32 calls the flyout needs: where the tray icon is, which monitor and DPI it is on, and an exact window position.</summary>
internal static partial class NativeMethods
{
    private const int MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpShowWindow = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [LibraryImport("shell32.dll")]
    private static partial int Shell_NotifyIconGetRect(in NotifyIconIdentifier identifier, out Rect rect);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromPoint(Point point, int flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr window, out Rect rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    /// <summary>The notification icon's rectangle in pixels, or null when the shell cannot say (the icon is hidden, or the shell is not there yet).</summary>
    public static PixelRect? GetTrayIconRect(System.Windows.Forms.NotifyIcon icon)
    {
        // NotifyIcon keeps the window handle and the id it registered with the shell in private fields; the shell needs both to find the icon.
        // If a future .NET renames them the lookup fails and the flyout falls back to the corner of the work area.
        try
        {
            var type = typeof(System.Windows.Forms.NotifyIcon);
            var window = type.GetField("_window", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(icon) as System.Windows.Forms.NativeWindow;
            var id = type.GetField("_id", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(icon);
            if (window is null || window.Handle == IntPtr.Zero || id is not uint number)
            {
                return null;
            }

            var identifier = new NotifyIconIdentifier
            {
                Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
                Window = window.Handle,
                Id = number,
            };
            return Shell_NotifyIconGetRect(identifier, out var rect) == 0 && rect.Right > rect.Left
                ? new PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom)
                : null;
        }
        catch (Exception ex) when (ex is TargetException or FieldAccessException or MemberAccessException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>The monitor under a pixel position: its bounds, its work area (without the taskbar) and its scale (1.0 at 96 dpi).</summary>
    public static (PixelRect Monitor, PixelRect Work, double Scale) GetMonitorAt(int x, int y)
    {
        var handle = MonitorFromPoint(new Point { X = x, Y = y }, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(handle, ref info))
        {
            var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
            var primary = new PixelRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            return (primary, primary, 1.0);
        }

        var scale = GetDpiForMonitor(handle, MdtEffectiveDpi, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96.0 : 1.0;
        return (
            new PixelRect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom),
            new PixelRect(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom),
            scale);
    }

    public static PixelRect? GetWindowPixels(IntPtr window) =>
        GetWindowRect(window, out var rect) ? new PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom) : null;

    /// <summary>Moves a window to an exact pixel position without resizing or activating it, and keeps it topmost.</summary>
    public static void MoveTopmost(IntPtr window, int x, int y) =>
        _ = SetWindowPos(window, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
}
