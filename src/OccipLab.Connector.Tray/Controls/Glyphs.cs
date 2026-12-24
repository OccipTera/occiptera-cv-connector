using System.Globalization;
using System.Windows.Media;

namespace OccipLab.Connector.Tray.Controls;

/// <summary>
/// The icons of the mocks (Lucide, 24 x 24, stroked 2 px with round ends), as path data so the project carries no image per icon and
/// every icon takes the colour of its text. <see cref="Glyph"/> draws them.
/// </summary>
public static class Glyphs
{
    private static readonly Dictionary<string, string> Data = new(StringComparer.Ordinal)
    {
        ["bell"] = "M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9M10.3 21a1.94 1.94 0 0 0 3.4 0",
        ["check"] = "M20 6 9 17l-5-5",
        ["x"] = "M18 6 6 18M6 6l12 12",
        ["minus"] = "M5 12h14",
        ["square"] = Rect(4, 4, 16, 16, 2),
        ["pause"] = Rect(14, 4, 4, 16, 1) + Rect(6, 4, 4, 16, 1),
        ["play"] = "M6 3 20 12 6 21Z",
        ["download"] = "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4M7 10l5 5 5-5M12 15V3",
        ["ellipsis"] = Circle(12, 12, 1) + Circle(19, 12, 1) + Circle(5, 12, 1),
        ["ext"] = "M15 3h6v6M10 14 21 3M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6",
        ["file"] = "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7ZM14 2v4a2 2 0 0 0 2 2h4M10 9H8M16 13H8M16 17H8",
        ["ccheck"] = Circle(12, 12, 10) + "M9 12l2 2 4-4",
        ["cstop"] = Circle(12, 12, 10) + Rect(9, 9, 6, 6, 1),
        ["cpause"] = Circle(12, 12, 10) + "M10 15V9M14 15V9",
        ["talert"] = "M21.73 18l-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3M12 9v4M12 17h.01",
        ["calert"] = Circle(12, 12, 10) + "M12 8v4M12 16h.01",
        ["info"] = Circle(12, 12, 10) + "M12 16v-4M12 8h.01",
        ["loader"] = "M21 12a9 9 0 1 1-6.219-8.56",
        ["cright"] = "M9 18l6-6-6-6",
        ["cdown"] = "M6 9l6 6 6-6",
        ["cup"] = "M18 15l-6-6-6 6",
        ["cpu"] = Rect(4, 4, 16, 16, 2) + Rect(9, 9, 6, 6, 1) + "M15 2v2M15 20v2M2 15h2M2 9h2M20 15h2M20 9h2M9 2v2M9 20v2",
        ["shield"] = "M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z",
        ["crosshair"] = Circle(12, 12, 10) + "M22 12h-4M6 12H2M12 6V2M12 22v-4",
        ["anchor"] = "M12 22V8M5 12H2a10 10 0 0 0 20 0h-3" + Circle(12, 5, 3),
        ["cap"] = "M21.42 10.922a1 1 0 0 0-.019-1.838L12.83 5.18a2 2 0 0 0-1.66 0L2.6 9.08a1 1 0 0 0 0 1.832l8.57 3.908a2 2 0 0 0 1.66 0zM22 10v6M6 12.5V16a6 3 0 0 0 12 0v-3.5",
        ["unplug"] = "M19 5l3-3M2 22l3-3M6.3 20.3a2.4 2.4 0 0 0 3.4 0L12 18l-6-6-2.3 2.3a2.4 2.4 0 0 0 0 3.4ZM7.5 13.5L10 11M10.5 16.5L13 14M12 6l6 6 2.3-2.3a2.4 2.4 0 0 0 0-3.4l-2.6-2.6a2.4 2.4 0 0 0-3.4 0Z",
        ["activity"] = "M22 12h-2.48a2 2 0 0 0-1.93 1.46l-2.35 8.36a.25.25 0 0 1-.48 0L9.24 2.18a.25.25 0 0 0-.48 0l-2.35 8.36A2 2 0 0 1 4.49 12H2",
        ["retry"] = "M21 12a9 9 0 1 1-9-9c2.52 0 4.93 1 6.74 2.74L21 8M21 3v5h-5",
        ["power"] = "M12 2v10M18.4 6.6a9 9 0 1 1-12.77.04",
        ["clock"] = Circle(12, 12, 10) + "M12 6v6l4 2",
        ["moon"] = "M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z",
        ["sun"] = Circle(12, 12, 4) + "M12 2v2M12 20v2M4.93 4.93l1.41 1.41M17.66 17.66l1.41 1.41M2 12h2M20 12h2M6.34 17.66l-1.41 1.41M19.07 4.93l-1.41 1.41",
        ["palette"] = Circle(13.5, 6.5, 0.5) + Circle(17.5, 10.5, 0.5) + Circle(8.5, 7.5, 0.5) + Circle(6.5, 12.5, 0.5)
            + "M12 2C6.5 2 2 6.5 2 12s4.5 10 10 10c.926 0 1.648-.746 1.648-1.688 0-.437-.18-.835-.437-1.125-.29-.289-.438-.652-.438-1.125a1.64 1.64 0 0 1 1.668-1.668h1.996c3.051 0 5.555-2.503 5.555-5.554C21.965 6.012 17.461 2 12 2z",
        ["app"] = Rect(3, 3, 18, 18, 2) + "M3 9h18M9 21V9",
    };

    /// <summary>The icon names, for tests and for any window that lists them.</summary>
    public static IEnumerable<string> Names => Data.Keys;

    public static bool Has(string name) => Data.ContainsKey(name);

    /// <summary>The frozen geometry of an icon (24 x 24 space), or null for a name that is not one.</summary>
    public static Geometry? Get(string name)
    {
        if (!Data.TryGetValue(name, out var path))
        {
            return null;
        }

        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    private static string Num(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>A circle as two arcs, since path data has no circle.</summary>
    private static string Circle(double cx, double cy, double r) =>
        $"M{Num(cx - r)} {Num(cy)}a{Num(r)} {Num(r)} 0 1 0 {Num(2 * r)} 0a{Num(r)} {Num(r)} 0 1 0 {Num(-2 * r)} 0Z";

    /// <summary>A rounded rectangle as a closed path.</summary>
    private static string Rect(double x, double y, double w, double h, double rx) =>
        $"M{Num(x + rx)} {Num(y)}h{Num(w - 2 * rx)}a{Num(rx)} {Num(rx)} 0 0 1 {Num(rx)} {Num(rx)}v{Num(h - 2 * rx)}" +
        $"a{Num(rx)} {Num(rx)} 0 0 1 {Num(-rx)} {Num(rx)}h{Num(-(w - 2 * rx))}a{Num(rx)} {Num(rx)} 0 0 1 {Num(-rx)} {Num(-rx)}" +
        $"v{Num(-(h - 2 * rx))}a{Num(rx)} {Num(rx)} 0 0 1 {Num(rx)} {Num(-rx)}Z";
}
