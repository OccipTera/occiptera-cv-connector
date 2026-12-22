using OccipLab.Connector.Tray.Flyout;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>Where the flyout goes: beside the notification area on every taskbar edge, on the icon's monitor, inside the work area (device pixels).</summary>
public sealed class FlyoutPlacementTests
{
    private static readonly PixelRect Monitor = new(0, 0, 1920, 1080);
    private static readonly (int Width, int Height) Size = (354, 400);

    [Fact]
    public void A_bottom_taskbar_puts_the_flyout_above_it_centred_on_the_icon()
    {
        var work = new PixelRect(0, 0, 1920, 1032);
        var icon = new PixelRect(1700, 1040, 1730, 1072);

        var (x, y) = FlyoutPlacement.Place(Monitor, work, icon, Size, 8);

        Assert.Equal(TaskbarEdge.Bottom, FlyoutPlacement.EdgeOf(Monitor, work, icon));
        Assert.Equal(1715 - 177, x);
        Assert.Equal(1032 - 400 - 8, y);
    }

    [Fact]
    public void An_icon_near_the_right_corner_keeps_the_flyout_on_screen()
    {
        var work = new PixelRect(0, 0, 1920, 1032);
        var icon = new PixelRect(1880, 1040, 1910, 1072);

        var (x, _) = FlyoutPlacement.Place(Monitor, work, icon, Size, 8);

        Assert.Equal(1920 - 354 - 8, x);
    }

    [Fact]
    public void A_top_taskbar_puts_the_flyout_below_it()
    {
        var work = new PixelRect(0, 48, 1920, 1080);
        var icon = new PixelRect(1700, 8, 1730, 40);

        var (x, y) = FlyoutPlacement.Place(Monitor, work, icon, Size, 8);

        Assert.Equal(TaskbarEdge.Top, FlyoutPlacement.EdgeOf(Monitor, work, icon));
        Assert.Equal(1715 - 177, x);
        Assert.Equal(48 + 8, y);
    }

    [Fact]
    public void A_left_taskbar_puts_the_flyout_to_its_right()
    {
        var work = new PixelRect(60, 0, 1920, 1080);
        var icon = new PixelRect(10, 1000, 50, 1040);

        var (x, y) = FlyoutPlacement.Place(Monitor, work, icon, Size, 8);

        Assert.Equal(TaskbarEdge.Left, FlyoutPlacement.EdgeOf(Monitor, work, icon));
        Assert.Equal(60 + 8, x);
        Assert.Equal(1080 - 400 - 8, y); // clamped: the icon is at the bottom of the bar
    }

    [Fact]
    public void A_right_taskbar_puts_the_flyout_to_its_left()
    {
        var work = new PixelRect(0, 0, 1860, 1080);
        var icon = new PixelRect(1870, 500, 1910, 540);

        var (x, y) = FlyoutPlacement.Place(Monitor, work, icon, Size, 8);

        Assert.Equal(TaskbarEdge.Right, FlyoutPlacement.EdgeOf(Monitor, work, icon));
        Assert.Equal(1860 - 354 - 8, x);
        Assert.Equal(520 - 200, y);
    }

    [Fact]
    public void An_auto_hidden_taskbar_uses_the_nearest_edge_and_the_icon()
    {
        var icon = new PixelRect(1700, 1050, 1730, 1080);

        var (x, y) = FlyoutPlacement.Place(Monitor, Monitor, icon, Size, 8);

        Assert.Equal(TaskbarEdge.Bottom, FlyoutPlacement.EdgeOf(Monitor, Monitor, icon));
        Assert.Equal(1715 - 177, x);
        Assert.Equal(1050 - 400 - 8, y);
    }

    [Fact]
    public void A_second_monitor_keeps_the_flyout_on_that_monitor()
    {
        var second = new PixelRect(1920, 0, 3840, 1080);
        var work = new PixelRect(1920, 0, 3840, 1032);
        var icon = new PixelRect(3800, 1040, 3830, 1072);

        var (x, y) = FlyoutPlacement.Place(second, work, icon, Size, 8);

        Assert.InRange(x, 1920, 3840 - 354);
        Assert.InRange(y, 0, 1032 - 400);
    }

    [Fact]
    public void A_flyout_taller_than_the_work_area_still_starts_on_screen()
    {
        var work = new PixelRect(0, 0, 1920, 300);
        var icon = new PixelRect(1700, 310, 1730, 340);

        var (_, y) = FlyoutPlacement.Place(new PixelRect(0, 0, 1920, 340), work, icon, Size, 8);

        Assert.Equal(8, y);
    }

    [Fact]
    public void Without_an_icon_rectangle_the_corner_of_the_work_area_is_used()
    {
        var work = new PixelRect(0, 0, 1920, 1032);
        var corner = FlyoutPlacement.CornerIcon(work);

        var (x, y) = FlyoutPlacement.Place(Monitor, work, corner, Size, 8);

        Assert.Equal(1920 - 354 - 8, x);
        Assert.Equal(1032 - 400 - 8, y);
    }
}
