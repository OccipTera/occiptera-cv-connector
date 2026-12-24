using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace OccipLab.Connector.Tray.Controls;

/// <summary>
/// The OccipLab loader: the web app's <c>occiplab-loader.svg</c> drawn in WPF (which cannot play the SVG's CSS). The mark's wave is drawn dimly underneath
/// while a bright stretch of it flows along the path, and the orange square hops, turns a quarter and lands, over a 1.6 second loop. The colours are the
/// brand's own and read on both themes. It animates only while it is visible, and not at all when Windows has animations off
/// (<see cref="SystemParameters.ClientAreaAnimation"/>), as <c>prefers-reduced-motion</c> does in the SVG: it then shows the whole mark, still.
/// The control that places it carries the accessible name.
/// </summary>
public sealed class Loader : Decorator
{
    private const string WaveData = "M70,392 C54,270 110,200 190,206 C292,214 262,352 356,356 C420,358 456,306 448,240";
    private const double Thickness = 92;
    private static readonly TimeSpan Loop = TimeSpan.FromSeconds(1.6);
    private static readonly KeySpline Ease = new(0.42, 0, 0.58, 1);

    private readonly Path _wave;
    private readonly TranslateTransform _hop = new();
    private readonly RotateTransform _turn = new(0, 62, 62);
    private readonly double _unit;

    public Loader()
    {
        IsHitTestVisible = false;
        Width = Height = 96;

        var geometry = Geometry.Parse(WaveData);
        geometry.Freeze();
        // The SVG measures its dashes in a path of length 100; one such unit is this many stroke widths.
        _unit = PathLength(geometry) / 100 / Thickness;

        var ghost = new Path { Data = geometry, Stroke = WaveBrush(), StrokeThickness = Thickness, Opacity = 0.22 };
        ghost.StrokeStartLineCap = ghost.StrokeEndLineCap = PenLineCap.Round;
        _wave = new Path { Data = geometry, Stroke = WaveBrush(), StrokeThickness = Thickness };
        _wave.StrokeStartLineCap = _wave.StrokeEndLineCap = _wave.StrokeDashCap = PenLineCap.Round;

        var square = new Rectangle { Width = 124, Height = 124, Fill = SquareBrush(), RenderTransform = new TransformGroup { Children = [_turn, _hop] } };
        Canvas.SetLeft(square, 278);
        Canvas.SetTop(square, 60);

        // The SVG's view box is 10,-16 to 510,450.
        var art = new Canvas { Width = 500, Height = 466, RenderTransform = new TranslateTransform(-10, 16) };
        art.Children.Add(ghost);
        art.Children.Add(_wave);
        art.Children.Add(square);
        var frame = new Canvas { Width = 500, Height = 466 };
        frame.Children.Add(art);
        Child = new Viewbox { Child = frame, Stretch = Stretch.Uniform };

        IsVisibleChanged += (_, _) => Run(IsVisible);
        Loaded += (_, _) => Run(IsVisible);
        Unloaded += (_, _) => Run(false);
    }

    private void Run(bool on)
    {
        if (on && SystemParameters.ClientAreaAnimation)
        {
            Start();
        }
        else
        {
            Stop();
        }
    }

    private void Start()
    {
        // A dash of 100 and a gap of 200 (in path units) slides along the path: in from the start, held whole, out past the end.
        _wave.StrokeDashArray = [100 * _unit, 200 * _unit];
        _wave.BeginAnimation(Shape.StrokeDashOffsetProperty, Frames((0, 112 * _unit), (0.45, 0), (0.65, 0), (1, -112 * _unit)));
        _hop.BeginAnimation(TranslateTransform.YProperty, Frames((0, 0), (0.30, 0), (0.55, -40), (0.80, 0), (1, 0)));
        _turn.BeginAnimation(RotateTransform.AngleProperty, Frames((0, 0), (0.30, 0), (0.55, 45), (0.80, 90), (1, 90)));
    }

    private void Stop()
    {
        _wave.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
        _hop.BeginAnimation(TranslateTransform.YProperty, null);
        _turn.BeginAnimation(RotateTransform.AngleProperty, null);
        _wave.StrokeDashArray = null;
        _wave.StrokeDashOffset = 0;
        _hop.Y = 0;
        _turn.Angle = 0;
    }

    private static DoubleAnimationUsingKeyFrames Frames(params (double Time, double Value)[] frames)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = Loop, RepeatBehavior = RepeatBehavior.Forever };
        foreach (var (time, value) in frames)
        {
            animation.KeyFrames.Add(new SplineDoubleKeyFrame(value, KeyTime.FromPercent(time), Ease));
        }

        return animation;
    }

    private static double PathLength(Geometry geometry)
    {
        var flat = geometry.GetFlattenedPathGeometry(0.05, ToleranceType.Absolute);
        double length = 0;
        foreach (var figure in flat.Figures)
        {
            var from = figure.StartPoint;
            foreach (var segment in figure.Segments.OfType<PolyLineSegment>())
            {
                foreach (var point in segment.Points)
                {
                    length += (point - from).Length;
                    from = point;
                }
            }
        }

        return length;
    }

    private static LinearGradientBrush WaveBrush()
    {
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(60, 430),
            EndPoint = new Point(470, 120),
            GradientStops = [new GradientStop(Color.FromRgb(0x6A, 0x22, 0xF0), 0), new GradientStop(Color.FromRgb(0x3D, 0x6B, 0xFF), 0.5), new GradientStop(Color.FromRgb(0x14, 0xDC, 0xCB), 1)],
        };
        brush.Freeze();
        return brush;
    }

    /// <summary>The square's gradient in its own coordinates (the SVG gives it in the drawing's, from 270,82 to 410,222; the square sits at 278,60).</summary>
    private static LinearGradientBrush SquareBrush()
    {
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(-8, 22),
            EndPoint = new Point(132, 162),
            GradientStops = [new GradientStop(Color.FromRgb(0xFF, 0xD8, 0x4D), 0), new GradientStop(Color.FromRgb(0xFF, 0x6A, 0x00), 1)],
        };
        brush.Freeze();
        return brush;
    }
}
