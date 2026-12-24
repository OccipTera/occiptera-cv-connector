using OccipLab.Connector.Presentation;

namespace OccipLab.Connector.Presentation.Tests;

/// <summary>The window's text helpers: the same bytes must read the same on every machine, in the words the mock uses.</summary>
public sealed class FormatTests
{
    [Fact]
    public void Size_below_one_gigabyte_says_whole_megabytes()
    {
        Assert.Equal("820 MB", Format.Size(859832320));
    }

    [Fact]
    public void Size_at_and_above_one_gigabyte_says_one_decimal_gigabytes()
    {
        Assert.Equal("1.5 GB", Format.Size((long)(1.5 * 1073741824)));
    }

    [Fact]
    public void Gb_always_says_gigabytes_with_one_decimal()
    {
        Assert.Equal("0.5 GB", Format.Gb(536870912));
        Assert.Equal("3.1 GB", Format.Gb((long)(3.1 * 1073741824)));
    }

    [Fact]
    public void GbNumber_is_the_same_without_the_unit()
    {
        Assert.Equal("0.5", Format.GbNumber(536870912));
        Assert.Equal("1.8", Format.GbNumber((long)(1.8 * 1073741824)));
    }

    [Fact]
    public void Speed_says_megabytes_per_second_with_one_decimal()
    {
        Assert.Equal("24.6 MB/s", Format.Speed(25795379));
    }

    [Fact]
    public void TimeLeft_is_null_when_the_speed_is_unknown()
    {
        Assert.Null(Format.TimeLeft(1073741824, 0));
        Assert.Null(Format.TimeLeft(1073741824, -1));
    }

    [Fact]
    public void TimeLeft_is_null_when_nothing_is_left()
    {
        Assert.Null(Format.TimeLeft(0, 25795379));
    }

    [Fact]
    public void TimeLeft_under_a_minute_says_seconds()
    {
        Assert.Equal("about 20 s left", Format.TimeLeft(20 * 25795379, 25795379));
    }

    [Fact]
    public void TimeLeft_from_45_seconds_says_whole_minutes()
    {
        Assert.Equal("about 1 min left", Format.TimeLeft(54 * 25795379, 25795379));
    }

    [Fact]
    public void TimeLeft_rounds_minutes_to_the_nearest_whole_minute()
    {
        Assert.Equal("about 2 min left", Format.TimeLeft(99L * 25795379, 25795379));
    }

    [Fact]
    public void Percent_of_null_says_nothing()
    {
        Assert.Equal(string.Empty, Format.Percent(null));
    }

    [Fact]
    public void Percent_rounds_to_a_whole_number()
    {
        Assert.Equal("41%", Format.Percent(40.5));
    }

    [Fact]
    public void Percent_clamps_to_zero_and_one_hundred()
    {
        Assert.Equal("0%", Format.Percent(-3));
        Assert.Equal("100%", Format.Percent(140));
    }

    [Fact]
    public void Capitalise_upper_cases_the_first_letter_only()
    {
        Assert.Equal("Tracking", Format.Capitalise("tracking"));
        Assert.Equal("Shared base layer", Format.Capitalise("shared base layer"));
        Assert.Equal(string.Empty, Format.Capitalise(""));
    }

    [Fact]
    public void KindWord_says_the_three_known_kinds_in_the_window_s_words()
    {
        Assert.Equal("Tracking", Format.KindWord("tracking"));
        Assert.Equal("Re-anchoring", Format.KindWord("reanchor"));
        Assert.Equal("Training", Format.KindWord("training"));
    }

    [Fact]
    public void KindWord_of_another_kind_is_only_capitalised()
    {
        Assert.Equal("Export", Format.KindWord("export"));
    }

    [Fact]
    public void KindWord_does_not_care_about_the_case_of_the_kind()
    {
        Assert.Equal("Tracking", Format.KindWord("TRACKING"));
    }
}
