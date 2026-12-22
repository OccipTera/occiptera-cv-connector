using System.Globalization;

namespace OccipLab.Connector.Presentation;

/// <summary>
/// The text helpers of the connector window: sizes, speeds, time left, percents and kind words. Pure and culture-fixed,
/// so the same bytes read the same on every machine.
/// </summary>
public static class Format
{
    private const long GbBytes = 1073741824;
    private const long MbBytes = 1048576;

    /// <summary>A size in words: whole megabytes below one gigabyte, one decimal gigabyte at and above it.</summary>
    public static string Size(long bytes)
    {
        if (bytes < GbBytes)
        {
            var mb = Math.Round(bytes / (double)MbBytes, 0, MidpointRounding.AwayFromZero);
            return $"{mb.ToString("0", CultureInfo.InvariantCulture)} MB";
        }

        return $"{GbNumber(bytes)} GB";
    }

    /// <summary>Gigabytes with one decimal and the unit: 536870912 bytes is "0.5 GB".</summary>
    public static string Gb(long bytes) => $"{GbNumber(bytes)} GB";

    /// <summary>Gigabytes with one decimal and no unit: 536870912 bytes is "0.5".</summary>
    public static string GbNumber(long bytes) =>
        (Math.Round(bytes / (double)GbBytes, 1, MidpointRounding.AwayFromZero)).ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>A download speed in megabytes per second with one decimal: 25795379 bytes/s is "24.6 MB/s".</summary>
    public static string Speed(long bytesPerSecond)
    {
        var mb = Math.Round(bytesPerSecond / (double)MbBytes, 1, MidpointRounding.AwayFromZero);
        return $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB/s";
    }

    /// <summary>
    /// A sentence for how long the rest takes, or null when the speed is unknown (zero or less) or nothing is left:
    /// seconds under a minute, whole minutes after.
    /// </summary>
    public static string? TimeLeft(long remaining, long bytesPerSecond)
    {
        if (bytesPerSecond <= 0 || remaining <= 0)
        {
            return null;
        }

        var secs = (long)Math.Ceiling(remaining / (double)bytesPerSecond);
        return secs < 45
            ? $"about {secs} s left"
            : $"about {Math.Max(1, Math.Round(secs / 60.0))} min left";
    }

    /// <summary>A percent with no decimals, clamped to 0..100; null reads as nothing.</summary>
    public static string Percent(double? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        var whole = Math.Round(Math.Clamp(value.Value, 0, 100), 0, MidpointRounding.AwayFromZero);
        return $"{whole.ToString("0", CultureInfo.InvariantCulture)}%";
    }

    /// <summary>The first letter upper-case, the rest unchanged; the empty string stays empty.</summary>
    public static string Capitalise(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>The kind word of a job, in the words the window uses; anything else is only capitalised.</summary>
    public static string KindWord(string kind)
    {
        return kind.ToLowerInvariant() switch
        {
            "tracking" => "Tracking",
            "reanchor" => "Re-anchoring",
            "training" => "Training",
            _ => Capitalise(kind),
        };
    }
}
