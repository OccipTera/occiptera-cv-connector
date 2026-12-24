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

/// <summary>What the person asked of one download in the popup.</summary>
internal enum DownloadAction
{
    Pause,
    Resume,
    Stop,
    Retry,
}

/// <summary>
/// One download in the popup (<c>downloads-popup-*.png</c>): the runtime's name, its state in words with the progress, the buttons the state allows, the note
/// when a job waits for it, and the inline "Stop this download?" question that is asked only when stopping it would stop a job. Updated in place on every tick.
/// </summary>
internal sealed class DownloadRowView : Border
{
    private readonly Glyph _icon = Ui.Icon("download");
    private readonly TextBlock _name = Ui.Text(size: 13.5, semibold: true);
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal };
    private readonly Button _pause = Ui.IconButton("pause", "Pause");
    private readonly Button _resume = Ui.IconButton("play", "Resume");
    private readonly Button _stop = Ui.IconButton("cstop", "Stop");
    private readonly Button _retry = Ui.SmallButton("Retry", glyph: "retry");
    private readonly TextBlock _detail = Ui.Text(size: 12.5, brush: "TextMuted", wrap: true);
    private readonly ProgressBar _bar = new() { Margin = new Thickness(22, 0, 0, 0) };
    private readonly StackPanel _jobNote = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 8, 0, 0) };
    private readonly TextBlock _jobNoteText = Ui.Text(size: 12.5, brush: "AccentText", wrap: true);
    private readonly TextBlock _pauseNote = Ui.Text(DownloadsViewModel.PauseUnavailableNote, 12.5, brush: "TextMuted", wrap: true);
    private readonly Border _confirm = new() { Margin = new Thickness(22, 10, 0, 0), Padding = new Thickness(12, 10, 12, 10), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed };
    private readonly TextBlock _confirmTitle = Ui.Text(size: 12.5, semibold: true);
    private readonly TextBlock _confirmText = Ui.Text(size: 12.5, wrap: true);
    private readonly Button _keep = Ui.SmallButton("Keep downloading");
    private readonly Button _stopAnyway = Ui.SmallButton("Stop download and job", danger: true);
    private string _barKind = string.Empty;
    private bool _spinning;

    public DownloadRowView()
    {
        var top = Ui.Columns(Ui.Px(22), Ui.Star, Ui.Auto);
        Ui.In(top, _icon, 0);
        Ui.In(top, _name, 1);
        _actions.Children.Add(_retry);
        _actions.Children.Add(_pause);
        _actions.Children.Add(_resume);
        _actions.Children.Add(_stop);
        foreach (var button in new[] { _pause, _resume, _stop })
        {
            button.Margin = new Thickness(4, 0, 0, 0);
        }

        Ui.In(top, _actions, 2);

        _detail.Margin = new Thickness(22, 4, 0, 8);

        var note = new StackPanel();
        _jobNote.Children.Add(Ui.Icon("info", 14, "AccentText"));
        _jobNoteText.Margin = new Thickness(6, 0, 0, 0);
        _jobNote.Children.Add(_jobNoteText);
        _pauseNote.Margin = new Thickness(42, 2, 0, 0);
        note.Children.Add(_jobNote);
        note.Children.Add(_pauseNote);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        _stopAnyway.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(_keep);
        buttons.Children.Add(_stopAnyway);
        var confirm = new StackPanel();
        confirm.Children.Add(_confirmTitle);
        confirm.Children.Add(_confirmText);
        confirm.Children.Add(buttons);
        _confirm.Child = confirm;
        _confirm.SetResourceReference(BackgroundProperty, "WarningSoft");
        _confirm.SetResourceReference(BorderBrushProperty, "WarningBand");
        _confirm.SetValue(AutomationProperties.NameProperty, "Stop this download?");

        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(_detail);
        stack.Children.Add(_bar);
        stack.Children.Add(note);
        stack.Children.Add(_confirm);

        BorderThickness = new Thickness(0, 1, 0, 0);
        SetResourceReference(BorderBrushProperty, "Border");
        Padding = new Thickness(14, 12, 14, 12);
        Child = stack;

        _pause.Click += (_, _) => ActionRequested?.Invoke(this, DownloadAction.Pause);
        _resume.Click += (_, _) => ActionRequested?.Invoke(this, DownloadAction.Resume);
        _retry.Click += (_, _) => ActionRequested?.Invoke(this, DownloadAction.Retry);
        _stop.Click += (_, _) =>
        {
            if (Row?.StopNeedsConfirm == true)
            {
                ShowConfirm();
            }
            else
            {
                ActionRequested?.Invoke(this, DownloadAction.Stop);
            }
        };
        _keep.Click += (_, _) => _confirm.Visibility = Visibility.Collapsed;
        _stopAnyway.Click += (_, _) =>
        {
            _confirm.Visibility = Visibility.Collapsed;
            ActionRequested?.Invoke(this, DownloadAction.Stop);
        };
    }

    public event Action<DownloadRowView, DownloadAction>? ActionRequested;

    public DownloadRow? Row { get; private set; }

    /// <summary>The job's name for the stop question, set with each update.</summary>
    public bool IsConfirming => _confirm.Visibility == Visibility.Visible;

    public void Update(DownloadRow row)
    {
        Row = row;
        _name.Text = row.Title;
        _detail.Text = row.Detail;
        _detail.Margin = new Thickness(22, 4, 0, row.IsFinished ? 0 : 8);
        Ui.SetBrush(_detail, row.IsFailed ? "Danger" : row.IsFinished ? "Success" : "TextMuted");

        var (icon, brush) = row switch
        {
            { IsFinished: true } => ("ccheck", "Success"),
            { IsFailed: true } => ("calert", "Danger"),
            { IsPaused: true } => ("cpause", "TextMuted"),
            { IsIndeterminate: true } => ("loader", "TextMuted"),
            { Detail: "Waiting" } => ("clock", "TextMuted"),
            _ => ("download", "TextMuted"),
        };
        _icon.Kind = icon;
        Ui.SetBrush(_icon, brush);
        if (icon == "loader" && !_spinning)
        {
            _spinning = true;
            Ui.Spin(_icon);
        }
        else if (icon != "loader" && _spinning)
        {
            _spinning = false;
            _icon.RenderTransform = Transform.Identity;
        }

        _retry.Visibility = row.CanRetry ? Visibility.Visible : Visibility.Collapsed;
        _pause.Visibility = row.CanPause || row.PauseDisabledReason is not null ? Visibility.Visible : Visibility.Collapsed;
        _pause.IsEnabled = row.CanPause;
        var pauseHelp = row.PauseDisabledReason is null ? "Pause" : DownloadsViewModel.PauseUnavailableTip;
        _pause.ToolTip = pauseHelp;
        AutomationProperties.SetName(_pause, row.PauseDisabledReason is null ? $"Pause {row.Title}" : $"Pause {row.Title}: {DownloadsViewModel.PauseUnavailableTip}");
        _resume.Visibility = row.CanResume ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_resume, $"Resume {row.Title}");
        _stop.Visibility = row.CanStop ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_stop, $"Stop {row.Title}");
        AutomationProperties.SetName(_retry, $"Retry {row.Title}");

        _bar.Visibility = row.IsFinished ? Visibility.Collapsed : Visibility.Visible;
        if (!row.IsFinished)
        {
            var kind = row.IsIndeterminate ? "indeterminate" : row.IsFailed ? "failed" : row.IsPaused ? "paused" : "normal";
            if (kind != _barKind)
            {
                _barKind = kind;
                Ui.StyleBar(_bar, kind == "indeterminate" ? "indeterminate" : "normal", kind switch { "failed" => "Danger", "paused" => "TextMuted", _ => null });
            }

            _bar.Value = row.Percent ?? 0;
            AutomationProperties.SetName(_bar, $"{row.Title} download progress");
        }

        var waiting = row.JobNote is not null;
        _jobNote.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        _jobNoteText.Text = row.JobNote ?? string.Empty;
        _pauseNote.Visibility = row.PauseDisabledReason is not null ? Visibility.Visible : Visibility.Collapsed;

        if (!row.StopNeedsConfirm)
        {
            _confirm.Visibility = Visibility.Collapsed;
        }
        else if (IsConfirming)
        {
            FillConfirm(row);
        }
    }

    private void ShowConfirm()
    {
        if (Row is not { } row)
        {
            return;
        }

        FillConfirm(row);
        _confirm.Visibility = Visibility.Visible;
        _keep.Focus();
    }

    private void FillConfirm(DownloadRow row)
    {
        var text = ConfirmTexts.StopDownloadWithJob(row.WaitingJobKind ?? "a", row.WaitingJobName);
        _confirmTitle.Text = text.Title;
        _confirmText.Text = text.Message;
        AutomationProperties.SetHelpText(_confirm, text.Message);
    }
}

/// <summary>
/// The downloads popup: a card under the Downloads button listing every download (<c>downloads-popup-*.png</c>), with a caret pointing at the button, the
/// "Clear finished" link when something finished while the window was open, and the empty sentence when there is nothing. The popup closes with a click
/// outside it or Esc; the window dims behind it.
/// </summary>
internal sealed class DownloadsPopup
{
    public const double CardWidth = 380;
    private const double ShadowMargin = 14;
    private const double CaretHeight = 6;

    private readonly Popup _popup = new()
    {
        AllowsTransparency = true,
        StaysOpen = false,
        PopupAnimation = PopupAnimation.None,
        Placement = PlacementMode.Bottom,
    };

    private readonly StackPanel _rows = new();
    private readonly Dictionary<string, DownloadRowView> _views = new(StringComparer.Ordinal);
    private readonly Button _clear = new() { Style = (Style)Application.Current.FindResource("LinkButton"), Content = "Clear finished", HorizontalAlignment = HorizontalAlignment.Right };
    private readonly StackPanel _empty = new() { Margin = new Thickness(24, 28, 24, 28) };
    private readonly Canvas _caretHost = new() { Height = CaretHeight, Width = CardWidth };
    private readonly Polygon _caret = new() { Points = [new Point(0, CaretHeight), new Point(6, 0), new Point(12, CaretHeight)], StrokeThickness = 1 };
    private readonly Border _caretCover = new() { Width = 10, Height = 2 };
    private DateTime _closedUtc = DateTime.MinValue;

    public DownloadsPopup()
    {
        var head = new Grid { Margin = new Thickness(14, 12, 14, 12) };
        head.Children.Add(Ui.Text("Downloads", 15, semibold: true));
        head.Children.Add(_clear);

        var headBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = head };
        headBorder.SetResourceReference(Border.BorderBrushProperty, "Border");

        var emptyIcon = Ui.Icon("download", 28);
        emptyIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.Children.Add(emptyIcon);
        var emptyText = Ui.Text(string.Empty, 13, brush: "TextMuted", wrap: true);
        emptyText.TextAlignment = TextAlignment.Center;
        emptyText.Margin = new Thickness(0, 8, 0, 0);
        _empty.Children.Add(emptyText);
        _empty.Tag = emptyText;

        var card = new Border { Width = CardWidth, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        var inside = new StackPanel();
        inside.Children.Add(headBorder);
        inside.Children.Add(_rows);
        inside.Children.Add(_empty);
        card.Child = inside;
        AutomationProperties.SetName(card, "Downloads");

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

        _popup.Closed += (_, _) =>
        {
            _closedUtc = DateTime.UtcNow;
            Closed?.Invoke();
        };
        _popup.Opened += (_, _) => Opened?.Invoke();
        _clear.Click += (_, _) => ClearFinishedRequested?.Invoke();
    }

    public event Action? Opened;

    public event Action? Closed;

    public event Action<DownloadRow, DownloadAction>? ActionRequested;

    public event Action? ClearFinishedRequested;

    public bool IsOpen => _popup.IsOpen;

    /// <summary>True when the popup closed a moment ago: the click that closed it (outside it, on the button) must not open it again.</summary>
    public bool JustClosed => DateTime.UtcNow - _closedUtc < TimeSpan.FromMilliseconds(250);

    /// <summary>Opens the popup under <paramref name="target"/>, its left edge as the mock has it but kept inside <paramref name="window"/>, the caret under the button's middle.</summary>
    public void Open(FrameworkElement target, FrameworkElement window)
    {
        var buttonLeft = target.TranslatePoint(new Point(0, 0), window).X;
        var left = Math.Max(20, Math.Min(buttonLeft, window.ActualWidth - CardWidth - 20));
        _popup.PlacementTarget = target;
        // A transparent popup is placed by its own window (shadow margin included), so the offsets were set by looking at the result at 100% and 150%:
        // the card's left edge on `left`, its top 10 px under the button with the caret between.
        _popup.HorizontalOffset = left - buttonLeft - 20;
        _popup.VerticalOffset = 18 - ShadowMargin;
        Canvas.SetLeft(_caret, Math.Clamp(buttonLeft + (target.ActualWidth / 2) - left - 6, 12, CardWidth - 24));
        Canvas.SetLeft(_caretCover, Canvas.GetLeft(_caret) + 1);
        _popup.IsOpen = true;
        // Opened with the keyboard, the first enabled button takes the focus; Tab stays inside the popup until Esc closes it.
        if (System.Windows.Input.InputManager.Current.MostRecentInputDevice is System.Windows.Input.KeyboardDevice)
        {
            _popup.Dispatcher.BeginInvoke(
                () => _rows.Children.OfType<DownloadRowView>().SelectMany(r => FindEnabledButtons(r)).FirstOrDefault()?.Focus(),
                System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private static IEnumerable<Button> FindEnabledButtons(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { IsEnabled: true, IsVisible: true, Focusable: true } button)
            {
                yield return button;
            }

            foreach (var inner in FindEnabledButtons(child))
            {
                yield return inner;
            }
        }
    }

    public void Close() => _popup.IsOpen = false;

    /// <summary>Draws a status in place: rows added, removed and updated by role, the finished ones after them.</summary>
    public void Update(DownloadsViewModel view)
    {
        var items = view.Rows.Concat(view.FinishedRows).ToList();
        var keep = items.Select(r => (r.IsFinished ? "done:" : "live:") + r.Role).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _views.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            _rows.Children.Remove(_views[key]);
            _views.Remove(key);
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var key = (item.IsFinished ? "done:" : "live:") + item.Role;
            if (!_views.TryGetValue(key, out var rowView))
            {
                rowView = new DownloadRowView();
                rowView.ActionRequested += (v, action) => ActionRequested?.Invoke(v.Row!, action);
                _views[key] = rowView;
            }

            if (_rows.Children.Count <= i || !ReferenceEquals(_rows.Children[i], rowView))
            {
                _rows.Children.Remove(rowView);
                _rows.Children.Insert(Math.Min(i, _rows.Children.Count), rowView);
            }

            rowView.Update(item);
        }

        // The first row has no line above it: the header already has one below it.
        if (_rows.Children.Count > 0)
        {
            ((DownloadRowView)_rows.Children[0]).BorderThickness = new Thickness(0);
        }

        for (var i = 1; i < _rows.Children.Count; i++)
        {
            ((DownloadRowView)_rows.Children[i]).BorderThickness = new Thickness(0, 1, 0, 0);
        }

        _empty.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)_empty.Tag).Text = view.EmptyText;
        _clear.Visibility = view.FinishedRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
