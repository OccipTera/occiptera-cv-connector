using System.Xml.Linq;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// The OccipLab scheme (design 232): the accent is the same blue in both themes, and every text pair the owner listed clears WCAG 4.5:1.
/// The dictionaries are read as plain XML the same way the key-parity test in ThemeServiceTests reads them.
/// </summary>
public sealed class ThemePaletteTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument Theme(string file) => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Themes", file));

    /// <summary>The value of a key: the Color attribute of a brush, or the text of a Color element.</summary>
    private static string Value(XDocument document, string key)
    {
        var element = document.Root!.Elements().Single(e => (string?)e.Attribute(Xaml + "Key") == key);
        return element.Name.LocalName == "Color" ? element.Value.Trim() : element.Attribute("Color")?.Value ?? throw new InvalidOperationException("The key has no colour: " + key);
    }

    [Theory]
    [InlineData("Light.xaml", "#14152B", "#FFFFFF")]
    [InlineData("Dark.xaml", "#F3F3F8", "#0B1023")]
    public void The_accent_is_the_same_blue_in_both_themes(string file, string text, string surface)
    {
        var document = Theme(file);

        Assert.Equal("#2E73DB", Value(document, "Accent"));
        Assert.Equal("#2E73DB", Value(document, "AccentColor"));
        Assert.Equal(text, Value(document, "Text"));
        Assert.Equal(surface, Value(document, "Surface"));
        Assert.Equal("#FFFFFF", Value(document, "OnAccent"));
    }

    [Theory]
    [InlineData("Light.xaml")]
    [InlineData("Dark.xaml")]
    public void Every_text_pair_the_owner_listed_clears_wcag_4_5(string file)
    {
        var document = Theme(file);
        var theme = Path.GetFileNameWithoutExtension(file);

        foreach (var (foreground, background, pair) in new[]
                 {
                     ("Text", "Surface", "Text on Surface"),
                     ("Text", "SurfaceRaised", "Text on SurfaceRaised"),
                     ("TextMuted", "Surface", "TextMuted on Surface"),
                     ("TextMuted", "SurfaceRaised", "TextMuted on SurfaceRaised"),
                     ("AccentText", "AccentSoft", "AccentText on AccentSoft"),
                     ("AccentText", "SurfaceRaised", "AccentText on SurfaceRaised"),
                     ("OnAccent", "Accent", "OnAccent on Accent"),
                     ("OnAccent", "AccentHover", "OnAccent on AccentHover"),
                     ("OnDanger", "Danger", "OnDanger on Danger"),
                 })
        {
            var ratio = Contrast(Value(document, foreground), Value(document, background));
            Assert.True(ratio >= 4.5, $"{theme}: {pair} is {ratio:F2}:1, below the 4.5:1 the owner requires");
        }
    }

    private static double Contrast(string foreground, string background)
    {
        var lighter = Math.Max(Luminance(foreground), Luminance(background));
        var darker = Math.Min(Luminance(foreground), Luminance(background));
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>The WCAG relative luminance of an opaque #RRGGBB colour.</summary>
    private static double Luminance(string hex)
    {
        var value = hex.TrimStart('#');
        double Channel(int index)
        {
            var srgb = Convert.ToInt32(value.Substring(index * 2, 2), 16) / 255.0;
            return srgb <= 0.03928 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(0) + 0.7152 * Channel(1) + 0.0722 * Channel(2);
    }
}