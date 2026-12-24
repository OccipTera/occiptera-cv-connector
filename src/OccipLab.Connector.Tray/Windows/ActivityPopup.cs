using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray.Controls;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// The activity popup (design 25 section 13, <c>activity-popup-*.png</c>): a card under the bell with a caret pointing at it, one row for the latest action
/// (its words, the time it has taken, one line of detail, an indeterminate bar while it runs), "Clear" when it finished, "Dismiss" and "Try again" when it
/// failed, and a short footer. It closes with a click outside it or Esc, and it never dims the window. Drawn from an <see cref="ActivityView"/>.
/// </summary>
internal sealed class ActivityPopup
{
    public const double CardWidth = 340;
    private const double ShadowMargin = 14;
    private const double CaretHeight = 6;

    private readonly Popup _popup = new()
    {
        AllowsTransparency = true,
        StaysOpen = false,
        PopupAnimation = PopupAnimation.None,
        Placement = PlacementMode.Bottom,
    };

    private readonly Button _clear = new() { Style = (Style)Application.Current.FindResource("LinkButton"), Content = "Clear", HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed };
    private readonly StackPanel _row = new() { Margin = new Thickness(14, 12, 14, 12) };
    private readonly Glyph _icon = Ui.Icon("loader", 16, "AccentText");
    private readonly TextBlock _title = Ui.Text(string.Empty, 13.5, semibold: true);
    private readonly TextBlock _elapsed = Ui.Text(string.Empty, 12, brush: "TextMuted");
    private readonly TextBlock _detail = Ui.Text(string.Empty, 12.5, brush: "TextMuted", wrap: true);
    private readonly ProgressBar _bar = new() { Margin = new Thickness(26, 8, 0, 0) };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(26, 10, 0, 0) };
    private readonly Button _dismiss = Ui.SmallButton("Dismiss");
    private readonly Button _retry = Ui.SmallButton("Try again", glyph: "retry");
    private readonly Border _footer = new() { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 9, 14, 9) };
    private readonly TextBlock _footerText = Ui.Text(string.Empty, 12, brush: "TextMuted", wrap: true);
    private readonly StackPanel _empty = new() { Margin = new Thickness(24, 24, 24, 24) };
    private readonly Canvas _caretHost = new() { Height = CaretHeight, Width = CardWidth };
    private readonly Polygon _caret = new() { Points = [new Point(0, CaretHeight), new Point(6, 0), new Point(12, CaretHeight)], StrokeThickness = 1 };
    private readonly Border _caretCover = new() { Width = 10, Height = 2 };
    private DateTime _closedUtc = DateTime.MinValue;
    private ActivityPhase? _drawnPhase;

    public ActivityPopup()
    {
        var head = new Grid { Margin = new Thickness(14, 12, 14, 12) };
        head.Children.Add(Ui.Text("Activity", 15, semibold: true));
        head.Children.Add(_clear);
        var headBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = head };
        headBorder.SetResourceReference(Border.BorderBrushProperty, "Border");

        var top = Ui.Columns(Ui.Px(26), Ui.Star, Ui.Auto);
        Ui.In(top, _icon, 0);
        Ui.In(top, _title, 1);
        Ui.In(top, _elapsed, 2);
        _detail.Margin = new Thickness(26, 4, 0, 0);
        Ui.StyleBar(_bar, "indeterminate");
        _retry.Style = (Style)Application.Current.FindResource("PrimaryButton");
        _retry.Margin = new Thickness(8, 0, 0, 0);
        _buttons.Children.Add(_dismiss);
        _buttons.Children.Add(_retry);
        _row.Children.Add(top);
        _row.Children.Add(_detail);
        _row.Children.Add(_bar);
        _row.Children.Add(_buttons);

        var footer = Ui.Columns(Ui.Px(20), Ui.Star);
        Ui.In(footer, Ui.Icon("info", 14), 0);
        Ui.In(footer, _footerText, 1);
        _footer.Child = footer;
        _footer.SetResourceReference(Border.BorderBrushProperty, "Border");

        var emptyIcon = Ui.Icon("bell", 28);
        emptyIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.Children.Add(emptyIcon);
        var emptyText = Ui.Text("Nothing is running. Pausing, resuming and detaching show their progress here.", 13, brush: "TextMuted", wrap: true);
        emptyText.TextAlignment = TextAlignment.Center;
        emptyText.Margin = new Thickness(0, 8, 0, 0);
        _empty.Children.Add(emptyText);

        var card = new Border { Width = CardWidth, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        var inside = new StackPanel();
        inside.Children.Add(headBorder);
        inside.Children.Add(_row);
        inside.Children.Add(_footer);
        inside.Children.Add(_empty);
        card.Child = inside;
        AutomationProperties.SetName(card, "Activity");
        AutomationProperties.SetLiveSetting(_row, AutomationLiveSetting.Polite);

        _caret.SetResourceReference(Shape.FillProperty, "SurfaceRaised");
        _caret.SetResourceReference(Shape.StrokeProperty, "BorderStrong");
        _caretCover.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        _caretHost.Children.Add(_caret);
        _caretHost.Children.Add(_caretCover);
        Canvas.SetTop(_caret, 0);
        Canvas.SetTop(_caretCover, CaretHeight - 1);

        var stack = new StackPanel { Margin = new Thickness(ShadowMargin) };
        stack.Children.Add(_caretHost);
        card.Margin = new Thickness(0, -1, 0, 0);
        card.Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 8, Direction = 270, Opacity = 0.25, Color = (Color)Application.Current.FindResource("ShadowColor") };
        stack.Children.Add(card);
        _popup.Child = stack;
        System.Windows.Input.KeyboardNavigation.SetTabNavigation(stack, System.Windows.Input.KeyboardNavigationMode.Cycle);

        _popup.Opened += (_, _) => Opened?.Invoke();
        _popup.Closed += (_, _) =>
        {
            _closedUtc = DateTime.UtcNow;
            Closed?.Invoke();
        };
        _clear.Click += (_, _) => ClearRequested?.Invoke();
        _dismiss.Click += (_, _) => ClearRequested?.Invoke();
        _retry.Click += (_, _) => RetryRequested?.Invoke();
        Update(new ActivityTracker().View());
    }

    public event Action? Opened;

    public event Action? Closed;

    /// <summary>"Clear" on a finished action and "Dismiss" on a failed one: the window clears the action and the red band with it.</summary>
    public event Action? ClearRequested;

    /// <summary>"Try again": the window repeats the action that failed.</summary>
    public event Action? RetryRequested;

    public bool IsOpen => _popup.IsOpen;

    /// <summary>True when the popup closed a moment ago: the click that closed it (outside it, on the bell) must not open it again.</summary>
    public bool JustClosed => DateTime.UtcNow - _closedUtc < TimeSpan.FromMilliseconds(250);

    /// <summary>The visible state of the row, for tests: the title now drawn.</summary>
    public string TitleText => _title.Text;

    /// <summary>The detail line now drawn, for tests.</summary>
    public string DetailText => _detail.Text;

    /// <summary>Whether Dismiss and Try again are drawn, for tests.</summary>
    public bool ShowsRetry => _buttons.Visibility == Visibility.Visible;

    /// <summary>Opens the popup under <paramref name="target"/>, kept inside <paramref name="window"/>, the caret under the button's middle.</summary>
    public void Open(FrameworkElement target, FrameworkElement window)
    {
        var buttonLeft = target.TranslatePoint(new Point(0, 0), window).X;
        var left = Math.Max(20, Math.Min(buttonLeft, window.ActualWidth - CardWidth - 20));
        _popup.PlacementTarget = target;
        // The same offsets as the downloads popup: a transparent popup is placed by its own window, shadow margin included.
        _popup.HorizontalOffset = left - buttonLeft - 20;
        _popup.VerticalOffset = 18 - ShadowMargin;
        Canvas.SetLeft(_caret, Math.Clamp(buttonLeft + (target.ActualWidth / 2) - left - 6, 12, CardWidth - 24));
        Canvas.SetLeft(_caretCover, Canvas.GetLeft(_caret) + 1);
        _popup.IsOpen = true;
        if (System.Windows.Input.InputManager.Current.MostRecentInputDevice is System.Windows.Input.KeyboardDevice)
        {
            _popup.Dispatcher.BeginInvoke(
                () => new[] { _retry, _dismiss, _clear }.FirstOrDefault(b => b.IsVisible)?.Focus(),
                System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    public void Close() => _popup.IsOpen = false;

    /// <summary>Draws the view in place (every second while an action runs, for its elapsed time).</summary>
    public void Update(ActivityView view)
    {
        var any = view.HasAction;
        _row.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _empty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        _clear.Visibility = view.CanClear && view.Phase == ActivityPhase.Done ? Visibility.Visible : Visibility.Collapsed;
        _footer.Visibility = any && view.Footer is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!any)
        {
            _drawnPhase = null;
            return;
        }

        _title.Text = view.Title;
        _detail.Text = view.Detail ?? string.Empty;
        _detail.Visibility = string.IsNullOrEmpty(view.Detail) ? Visibility.Collapsed : Visibility.Visible;
        _elapsed.Text = view.Elapsed ?? string.Empty;
        _footerText.Text = view.Footer ?? string.Empty;
        _bar.Visibility = view.Phase == ActivityPhase.Running ? Visibility.Visible : Visibility.Collapsed;
        _buttons.Visibility = view.CanRetry ? Visibility.Visible : Visibility.Collapsed;
        Ui.SetBrush(_detail, view.Phase == ActivityPhase.Failed ? "Danger" : "TextMuted");

        if (view.Phase != _drawnPhase)
        {
            // The spinner starts once, on entering Running: restarting it every tick would make it jump.
            _drawnPhase = view.Phase;
            switch (view.Phase)
            {
                case ActivityPhase.Running:
                    _icon.Kind = "loader";
                    Ui.SetBrush(_icon, "AccentText");
                    Ui.Spin(_icon);
                    break;
                case ActivityPhase.Failed:
                    _icon.RenderTransform = Transform.Identity;
                    _icon.Kind = "calert";
                    Ui.SetBrush(_icon, "Danger");
                    break;
                default:
                    _icon.RenderTransform = Transform.Identity;
                    _icon.Kind = "ccheck";
                    Ui.SetBrush(_icon, "Success");
                    break;
            }
        }
    }
}
