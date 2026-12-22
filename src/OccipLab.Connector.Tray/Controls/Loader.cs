using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace OccipLab.Connector.Tray.Controls;

/// <summary>
/// The Foundry loader: the web app's <c>occiptera_loader.svg</c> redrawn as polygons with keyframe animations (WPF cannot play the SVG's CSS). Four blocks
/// pulse, slide into place and fill with colour over a 4.2 second loop. The colours are the brand's own and read on both themes. It animates only while
/// it is visible, and not at all when Windows has animations off (<see cref="SystemParameters.ClientAreaAnimation"/>), as <c>prefers-reduced-motion</c>
/// does in the SVG: it then shows the still blocks. The control that places it carries the accessible name.
/// </summary>
public sealed class Loader : Decorator
{
    private const double Side = 512;
    private static readonly TimeSpan Loop = TimeSpan.FromSeconds(4.2);

    private readonly List<Action> _start = [];
    private readonly List<Action> _stop = [];

    public Loader()
    {
        IsHitTestVisible = false;
        Width = Height = 96;
        var canvas = new Canvas { Width = Side, Height = Side };
        var brushes = Brushes();
        foreach (var block in LoaderShapes.Blocks)
        {
            canvas.Children.Add(Build(block, brushes));
        }

        Child = new Viewbox { Child = canvas, Stretch = Stretch.Uniform };
        IsVisibleChanged += (_, _) => Run(IsVisible);
        Loaded += (_, _) => Run(IsVisible);
        Unloaded += (_, _) => Run(false);
    }

    private void Run(bool on)
    {
        foreach (var action in on && SystemParameters.ClientAreaAnimation ? _start : _stop)
        {
            action();
        }
    }

    private Canvas Build(LoaderShapes.Block block, Dictionary<string, Brush> brushes)
    {
        var slide = new TranslateTransform();
        var drift = new TranslateTransform();
        var scale = new ScaleTransform(1, 1, block.CenterX, block.CenterY);

        var liquid = new Canvas { Opacity = 0 };
        foreach (var polygon in Polygons(block.Liquid, brushes))
        {
            liquid.Children.Add(polygon);
        }

        var inner = new Canvas { RenderTransform = slide };
        foreach (var polygon in Polygons(block.Base, brushes))
        {
            inner.Children.Add(polygon);
        }

        inner.Children.Add(liquid);
        var outer = new Canvas { RenderTransform = new TransformGroup { Children = [scale, drift] } };
        outer.Children.Add(inner);

        var pulse = Frames(block.Pulse);
        var move = Frames(block.Slide);
        var fill = Frames(block.Fill);
        _start.Add(() =>
        {
            outer.BeginAnimation(OpacityProperty, Track(pulse, 1));
            drift.BeginAnimation(TranslateTransform.XProperty, Track(pulse, 2, block.Dx));
            drift.BeginAnimation(TranslateTransform.YProperty, Track(pulse, 2, block.Dy));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Track(pulse, 3));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Track(pulse, 3));
            slide.BeginAnimation(TranslateTransform.XProperty, Track(move, 1));
            slide.BeginAnimation(TranslateTransform.YProperty, Track(move, 2));
            liquid.BeginAnimation(OpacityProperty, Track(fill, 1));
        });
        _stop.Add(() =>
        {
            outer.BeginAnimation(OpacityProperty, null);
            drift.BeginAnimation(TranslateTransform.XProperty, null);
            drift.BeginAnimation(TranslateTransform.YProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            liquid.BeginAnimation(OpacityProperty, null);
        });
        return outer;
    }

    private static IEnumerable<Polygon> Polygons(string shapes, Dictionary<string, Brush> brushes)
    {
        foreach (var shape in shapes.Split('|', StringSplitOptions.TrimEntries))
        {
            var split = shape.IndexOf(':', StringComparison.Ordinal);
            yield return new Polygon { Points = PointCollection.Parse(shape[(split + 1)..]), Fill = brushes[shape[..split]] };
        }
    }

    private static double[][] Frames(string track) =>
        [.. track.Split(';').Select(frame => frame.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray())];

    /// <summary>One column of a track as a looping animation; <paramref name="factor"/> scales the value (the pulse's drift is a fraction of the block's offset).</summary>
    private static DoubleAnimationUsingKeyFrames Track(double[][] frames, int column, double factor = 1)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = Loop, RepeatBehavior = RepeatBehavior.Forever };
        foreach (var frame in frames)
        {
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(frame[column] * factor, KeyTime.FromPercent(frame[0] / 100)));
        }

        return animation;
    }

    /// <summary>The SVG's seven vertical gradients, in user space from y 51.2 to 460.8 of the 512 square.</summary>
    private static Dictionary<string, Brush> Brushes()
    {
        var map = new Dictionary<string, Brush>(StringComparer.Ordinal);
        foreach (var (name, top, bottom) in new[]
        {
            ("purple", "#7B4FF8", "#5F38DC"), ("teal", "#2DD8CC", "#15AEBD"), ("orange", "#FFC448", "#FFAA2B"), ("yellow", "#FFD961", "#FFC247"),
            ("pale_top", "#FFE0A8", "#FFD08C"), ("pale_right", "#8EDDE0", "#7ED2D9"), ("pale_left", "#FFCB62", "#FFB93B"),
        })
        {
            var brush = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(top), (Color)ColorConverter.ConvertFromString(bottom), new Point(0, 51.2), new Point(0, 460.8))
            {
                MappingMode = BrushMappingMode.Absolute,
            };
            brush.Freeze();
            map[name] = brush;
        }

        return map;
    }
}
