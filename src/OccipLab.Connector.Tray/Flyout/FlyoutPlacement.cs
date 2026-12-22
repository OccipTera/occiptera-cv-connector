namespace OccipLab.Connector.Tray.Flyout;

/// <summary>A rectangle in device pixels (what the shell and the monitors report).</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public int CenterX => Left + (Width / 2);

    public int CenterY => Top + (Height / 2);
}

/// <summary>Which side of the screen the taskbar is on.</summary>
public enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right,
}

/// <summary>
/// Where the flyout goes (design 25 section 3): beside the notification area, on the side of the taskbar, on the monitor of the icon, and always
/// inside the work area. Pure device-pixel arithmetic, so every taskbar edge, an auto-hidden taskbar and an icon near a corner are tested.
/// </summary>
public static class FlyoutPlacement
{
    /// <summary>The edge the taskbar occupies: where the work area is smaller than the monitor, else the nearest edge to the icon.</summary>
    public static TaskbarEdge EdgeOf(PixelRect monitor, PixelRect work, PixelRect icon)
    {
        if (work.Bottom < monitor.Bottom)
        {
            return TaskbarEdge.Bottom;
        }

        if (work.Top > monitor.Top)
        {
            return TaskbarEdge.Top;
        }

        if (work.Left > monitor.Left)
        {
            return TaskbarEdge.Left;
        }

        if (work.Right < monitor.Right)
        {
            return TaskbarEdge.Right;
        }

        // An auto-hidden taskbar leaves the whole monitor as the work area: the nearest edge to the icon is where it hides.
        var toBottom = monitor.Bottom - icon.CenterY;
        var toTop = icon.CenterY - monitor.Top;
        var toLeft = icon.CenterX - monitor.Left;
        var toRight = monitor.Right - icon.CenterX;
        var nearest = Math.Min(Math.Min(toBottom, toTop), Math.Min(toLeft, toRight));
        return nearest == toBottom ? TaskbarEdge.Bottom
            : nearest == toTop ? TaskbarEdge.Top
            : nearest == toLeft ? TaskbarEdge.Left
            : TaskbarEdge.Right;
    }

    /// <summary>The top-left corner for a flyout of <paramref name="size"/> pixels (<paramref name="gap"/> pixels from the taskbar and the screen edge).</summary>
    public static (int X, int Y) Place(PixelRect monitor, PixelRect work, PixelRect icon, (int Width, int Height) size, int gap)
    {
        var edge = EdgeOf(monitor, work, icon);
        int x;
        int y;
        switch (edge)
        {
            case TaskbarEdge.Bottom:
                x = icon.CenterX - (size.Width / 2);
                y = (work.Bottom < monitor.Bottom ? work.Bottom : icon.Top) - size.Height - gap;
                break;
            case TaskbarEdge.Top:
                x = icon.CenterX - (size.Width / 2);
                y = (work.Top > monitor.Top ? work.Top : icon.Bottom) + gap;
                break;
            case TaskbarEdge.Left:
                x = (work.Left > monitor.Left ? work.Left : icon.Right) + gap;
                y = icon.CenterY - (size.Height / 2);
                break;
            default:
                x = (work.Right < monitor.Right ? work.Right : icon.Left) - size.Width - gap;
                y = icon.CenterY - (size.Height / 2);
                break;
        }

        return (Clamp(x, work.Left + gap, work.Right - size.Width - gap), Clamp(y, work.Top + gap, work.Bottom - size.Height - gap));
    }

    /// <summary>The corner of the work area on the primary side, used when the shell cannot say where the icon is.</summary>
    public static PixelRect CornerIcon(PixelRect work) => new(work.Right - 1, work.Bottom - 1, work.Right, work.Bottom);

    // A work area smaller than the flyout still puts the flyout's top-left corner on screen.
    private static int Clamp(int value, int min, int max) => max < min ? min : Math.Min(Math.Max(value, min), max);
}
