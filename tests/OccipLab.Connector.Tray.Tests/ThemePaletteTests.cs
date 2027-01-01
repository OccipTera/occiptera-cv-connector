using System.Xml.Linq;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// The OccipLab scheme (#802, copied from the app's tokens.css): the accent is the same blue in both themes, and every text pair the owner listed clears WCAG 4.5:1.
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
    [InlineData("Light.xaml", "#17181C", "#FAFAFB")]
    [InlineData("Dark.xaml", "#F1F2F4", "#17181C")]
    public void The_accent_is_the_same_blue_in_both_themes(string file, string text, string surface)
    {
        var document = Theme(file);

        Assert.Equal("#3563F0", Value(document, "Accent"));
        Assert.Equal("#3563F0", Value(document, "AccentColor"));
        Assert.Equal(text, Value(document, "Text"));
        Assert.Equal(surface, Value(document, "Surface"));
        Assert.Equal("#FFFFFF", Value(document, "OnAccent"));
    }

    [Theory]
    [InlineData("Light.xaml", "Surface", "#FAFAFB")]
    [InlineData("Light.xaml", "SurfaceRaised", "#FFFFFF")]
    [InlineData("Light.xaml", "Sunken", "#ECEDF0")]
    [InlineData("Light.xaml", "Border", "#E2E3E7")]
    [InlineData("Light.xaml", "BorderStrong", "#CDCFD6")]
    [InlineData("Light.xaml", "TextMuted", "#5B5D66")]
    [InlineData("Light.xaml", "AccentHover", "#2950D6")]
    [InlineData("Light.xaml", "AccentSoft", "#EDF1FF")]
    [InlineData("Light.xaml", "AccentText", "#2F58DE")]
    [InlineData("Dark.xaml", "Surface", "#17181C")]
    [InlineData("Dark.xaml", "SurfaceRaised", "#1E2025")]
    [InlineData("Dark.xaml", "Sunken", "#2B2D34")]
    [InlineData("Dark.xaml", "Border", "#2C2E35")]
    [InlineData("Dark.xaml", "BorderStrong", "#42454F")]
    [InlineData("Dark.xaml", "TextMuted", "#A3A5AE")]
    [InlineData("Dark.xaml", "AccentHover", "#2950D6")]
    [InlineData("Dark.xaml", "AccentSoft", "#232B47")]
    [InlineData("Dark.xaml", "AccentText", "#8FA8FF")]
    public void The_neutral_and_accent_tokens_are_the_apps_tokens_css_values(string file, string key, string expected)
    {
        Assert.Equal(expected, Value(Theme(file), key));
    }

    [Theory]
    [InlineData("Light.xaml")]
    [InlineData("Dark.xaml")]
    [InlineData("Controls.xaml")]
    public void No_navy_of_the_old_scheme_is_left(string file)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Themes", file)).ToUpperInvariant();

        foreach (var old in new[] { "14152B", "0B1023", "14192C", "272B3D", "F3F3F8", "2E73DB", "2563C8", "101D3C", "5A97F4", "1B2032" })
        {
            Assert.DoesNotContain(old, text);
        }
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