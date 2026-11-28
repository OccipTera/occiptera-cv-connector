using System.Drawing;
using System.Drawing.Drawing2D;

namespace FoundryConnector.Tray;

/// <summary>
/// The tray's icon, drawn in code so the project carries no binary asset: a chip glyph with a state dot. The dot's colour is a
/// shortcut only - the tooltip and the menu always say the state in words (04 section 2a).
/// </summary>
internal static class TrayIconFactory
{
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

    // One icon per state, kept for the life of the tray: Icon.FromHandle does not own the handle, so redrawing on every
    // refresh would leak one HICON per tick.
    private static readonly Dictionary<TrayIcon, Icon> Cached = new();

    public static Icon Create(TrayIcon state)
    {
        if (Cached.TryGetValue(state, out var cached))
        {
            return cached;
        }

        var icon = Draw(state);
        Cached[state] = icon;
        return icon;
    }

    private static Icon Draw(TrayIcon state)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // The chip: a rounded square with a smaller square inside, and pins on the four sides.
            using var chip = new Pen(Color.FromArgb(63, 79, 214), 2f);
            g.DrawRectangle(chip, 7, 7, 18, 18);
            g.DrawRectangle(chip, 13, 13, 6, 6);
            using var pin = new Pen(Color.FromArgb(63, 79, 214), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(pin, 12, 2, 12, 6);
            g.DrawLine(pin, 20, 2, 20, 6);
            g.DrawLine(pin, 12, 26, 12, 30);
            g.DrawLine(pin, 20, 26, 20, 30);
            g.DrawLine(pin, 2, 12, 6, 12);
            g.DrawLine(pin, 2, 20, 6, 20);
            g.DrawLine(pin, 26, 12, 30, 12);
            g.DrawLine(pin, 26, 20, 30, 20);

            // The state dot, bottom right, with a ring so it reads on any taskbar colour.
            using var dot = new SolidBrush(DotColors[state]);
            using var ring = new Pen(Color.FromArgb(223, 227, 234), 2f);
            g.FillEllipse(dot, 21, 21, 10, 10);
            g.DrawEllipse(ring, 21, 21, 10, 10);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }
}
