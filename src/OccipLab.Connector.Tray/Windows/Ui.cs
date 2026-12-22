using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OccipLab.Connector.Tray.Controls;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// Small builders for the main window's rows, so each row is a few lines and every colour is a dynamic reference to a theme brush (a theme swap restyles
/// open windows). Sizes are the mocks' (text 14, 13 and 12.5, tiles 32 and 28, controls 30 and 26 high).
/// </summary>
internal static class Ui
{
    public static TextBlock Text(string text = "", double size = 14, bool semibold = false, string brush = "Text", bool wrap = false)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };
        if (semibold)
        {
            block.FontWeight = FontWeights.SemiBold;
        }

        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    public static void SetBrush(TextBlock block, string brush) => block.SetResourceReference(TextBlock.ForegroundProperty, brush);

    public static Glyph Icon(string kind, double size = 16, string brush = "TextMuted")
    {
        var glyph = new Glyph(kind, size) { VerticalAlignment = VerticalAlignment.Center };
        glyph.SetResourceReference(Glyph.ForegroundProperty, brush);
        return glyph;
    }

    public static void SetBrush(Glyph glyph, string brush) => glyph.SetResourceReference(Glyph.ForegroundProperty, brush);

    /// <summary>The rounded accent-soft square an icon sits in (32 for a row, 28 for a job's kind).</summary>
    public static Border Tile(string glyph, double size = 32, double iconSize = 16)
    {
        var tile = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center };
        tile.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
        tile.Child = Icon(glyph, iconSize, "AccentText");
        tile.Child.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        return tile;
    }

    /// <summary>A small button (26 high, text 12) in the secondary or the danger style.</summary>
    public static Button SmallButton(string text, bool danger = false, string? glyph = null)
    {
        var button = new Button
        {
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            Style = (Style)Application.Current.FindResource(danger ? "DangerButton" : "SecondaryButton"),
        };
        SetButtonContent(button, text, glyph);
        AutomationProperties.SetName(button, text);
        return button;
    }

    /// <summary>A 26 by 26 icon button with its accessible name and tooltip (the popup's pause, resume and stop).</summary>
    public static Button IconButton(string glyph, string name)
    {
        var button = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Content = new Glyph(glyph, 14),
            Style = (Style)Application.Current.FindResource("SecondaryButton"),
            ToolTip = name,
        };
        ToolTipService.SetShowOnDisabled(button, true);
        AutomationProperties.SetName(button, name);
        return button;
    }

    public static void SetButtonContent(Button button, string text, string? glyph)
    {
        if (glyph is null)
        {
            button.Content = text;
            return;
        }

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new Glyph(glyph, 14) { VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        button.Content = panel;
    }

    /// <summary>A row of a card: the top border separates it from the header or the row above.</summary>
    public static Border RowFrame(UIElement content, double minHeight = 52)
    {
        var frame = new Border { MinHeight = minHeight, Padding = new Thickness(16, 9, 16, 9), BorderThickness = new Thickness(0, 1, 0, 0), Child = content };
        frame.SetResourceReference(Border.BorderBrushProperty, "Border");
        return frame;
    }

    public static Grid Columns(params GridLength[] widths)
    {
        var grid = new Grid();
        foreach (var width in widths)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }

        return grid;
    }

    public static GridLength Px(double value) => new(value);

    public static GridLength Star => new(1, GridUnitType.Star);

    public static GridLength Auto => GridLength.Auto;

    public static T In<T>(Grid grid, T element, int column)
        where T : UIElement
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
        return element;
    }

    /// <summary>Turns an icon round and round while it is visible (the loader of "Stopping" and "Preparing"); still when the user asked Windows for less motion.</summary>
    public static void Spin(Glyph glyph)
    {
        var rotate = new RotateTransform();
        glyph.RenderTransform = rotate;
        glyph.RenderTransformOrigin = new Point(0.5, 0.5);
        if (!SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        var animation = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever };
        rotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    /// <summary>A progress bar for a percent; the styles (normal, striped for preparing, indeterminate) are Controls.xaml's.</summary>
    public static void StyleBar(ProgressBar bar, string kind, string? foreground = null)
    {
        var key = kind switch
        {
            "striped" => "StripedProgressBar",
            "indeterminate" => "IndeterminateProgressBar",
            _ => null,
        };
        bar.Style = key is null ? (Style)Application.Current.FindResource(typeof(ProgressBar)) : (Style)Application.Current.FindResource(key);
        if (foreground is null)
        {
            bar.ClearValue(Control.ForegroundProperty);
        }
        else
        {
            bar.SetResourceReference(Control.ForegroundProperty, foreground);
        }
    }

    /// <summary>The brush key of a state's colour: the words always say the state, the colour only helps.</summary>
    public static string StatusBrush(string key) => key switch
    {
        "ok" or "ready" => "Success",
        "use" or "downloading" => "AccentText",
        "apps" or "missing" => "Warning",
        "failed" => "Danger",
        _ => "TextMuted",
    };
}
