using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace OccipLab.Connector.Tray;

/// <summary>
/// The tray's icon: the owner's icon (<c>Assets/app.ico</c>, frames 16 to 256) with a state dot over its bottom right corner, at the size the shell
/// asks for (16 px at 100%, 24 at 150%, 32 at 200%). The dot's colour is a shortcut only: the tooltip and the flyout always say the state in words
/// (04 section 2a).
/// </summary>
internal static class TrayIconFactory
{
    private const string IconUri = "pack://application:,,,/OccipLab.Connector.Tray;component/Assets/app.ico";

    private static readonly Dictionary<TrayIcon, Color> DotColors = new()
    {
        [TrayIcon.NotPaired] = Color.FromArgb(107, 114, 128),
        [TrayIcon.Idle] = Color.FromArgb(22, 163, 74),
        [TrayIcon.Busy] = Color.FromArgb(79, 93, 240),
        [TrayIcon.Preparing] = Color.FromArgb(79, 93, 240),
        [TrayIcon.Paused] = Color.FromArgb(107, 114, 128),
        [TrayIcon.NeedsAttention] = Color.FromArgb(217, 119, 6),
        [TrayIcon.ServiceNotRunning] = Color.FromArgb(220, 38, 38),
    };

    // One icon per state and size, kept for the life of the tray: Icon.FromHandle does not own the handle, so redrawing on every
    // refresh would leak one HICON per tick.
    private static readonly Dictionary<(TrayIcon State, int Size), Icon> Cached = [];

    public static Icon Create(TrayIcon state) => Create(state, SystemInformation.SmallIconSize.Width);

    public static Icon Create(TrayIcon state, int size)
    {
        if (Cached.TryGetValue((state, size), out var cached))
        {
            return cached;
        }

        var icon = Draw(state, size);
        Cached[(state, size)] = icon;
        return icon;
    }

    /// <summary>The state's dot colour, for tests.</summary>
    internal static Color DotColor(TrayIcon state) => DotColors[state];

    private static Icon Draw(TrayIcon state, int size)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);

            using (var baseIcon = LoadBase(size))
            {
                g.DrawImage(baseIcon.ToBitmap(), 0, 0, size, size);
            }

            // The state dot, bottom right, with a light ring so it reads on any taskbar colour: 10 px on the 32 px icon, in proportion at other sizes.
            var ring = Math.Max(1f, size / 16f);
            var diameter = Math.Max(6f, size * 10f / 32f);
            var left = size - diameter - (ring / 2f);
            var top = size - diameter - (ring / 2f);
            using var dot = new SolidBrush(DotColors[state]);
            using var ringPen = new Pen(Color.FromArgb(223, 227, 234), ring);
            g.FillEllipse(dot, left, top, diameter, diameter);
            g.DrawEllipse(ringPen, left, top, diameter, diameter);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }

    // The .ico holds 16, 20, 24, 32, 40, 48, 64 and 256: the Icon constructor picks the frame that fits the size best.
    private static Icon LoadBase(int size)
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri(IconUri, UriKind.Absolute))
            ?? throw new InvalidOperationException("The tray icon is not in the assembly.");
        using var stream = resource.Stream;
        return new Icon(stream, new Size(size, size));
    }
}
