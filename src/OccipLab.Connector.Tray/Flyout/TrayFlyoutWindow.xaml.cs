using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OccipLab.Connector.Tray.Controls;

namespace OccipLab.Connector.Tray.Flyout;

/// <summary>
/// The tray's flyout: a borderless, topmost WPF window placed beside the notification area (not a native menu, so it takes our theme). It closes when it
/// loses focus or on Esc, every row is a button reachable with the arrow keys, Tab and Enter, and "Pause new work" opens a second small card. It only
/// draws a <see cref="TrayFlyoutViewModel"/> and says what was chosen; what to do is the host's (<see cref="TrayApp"/>).
/// </summary>
public partial class TrayFlyoutWindow : Window
{
    private const double ShadowMargin = 12;
    private const double GapFromTaskbar = 8;

    private readonly List<Button> _rows = [];
    private readonly List<Button> _pauseRows = [];
    private TrayFlyoutViewModel? _shown;
    private Button? _pauseRow;

    public TrayFlyoutWindow()
    {
        InitializeComponent();
        BuildPauseRows();
        Deactivated += (_, _) => HideFlyout();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>A row was chosen (the flyout is already hidden). "Pause new work" is not raised: its submenu raises <see cref="PauseChosen"/>.</summary>
    public event Action<FlyoutAction>? ActionChosen;

    /// <summary>A pause length was chosen from the submenu.</summary>
    public event Action<PauseChoice>? PauseChosen;

    /// <summary>When the flyout last hid itself; the host uses it to tell a click on the icon that closed it from one that opens it.</summary>
    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;

    /// <summary>The rows now shown, for tests and for the host.</summary>
    public IReadOnlyList<Button> Rows => _rows;

    /// <summary>The pause lengths, in order.</summary>
    public IReadOnlyList<Button> PauseRows => _pauseRows;

    public bool IsPauseMenuOpen => PauseMenu.IsOpen;

    /// <summary>Shows a state: the header always, the rows only when they differ from what is drawn.</summary>
    public void Update(TrayFlyoutViewModel view)
    {
        TitleText.Text = view.Title;
        DetailText.Text = view.Detail;
        Dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, DotKey(view.Dot));
        RunProgress.Visibility = view.ProgressPercent is null ? Visibility.Collapsed : Visibility.Visible;
        RunProgress.Value = view.ProgressPercent ?? 0;
        RunProgress.Style = (Style)FindResource(view.StripedProgress ? "StripedProgressBar" : typeof(ProgressBar));
        AutomationProperties.SetHelpText(RunProgress, view.Detail);

        if (_shown is null || !_shown.Entries.SequenceEqual(view.Entries))
        {
            BuildRows(view);
        }

        _shown = view;
    }

    /// <summary>
    /// Shows the flyout beside the icon at <paramref name="icon"/> (device pixels) on the icon's monitor; without a rectangle it goes to the bottom-right
    /// corner of the primary work area. It is placed in pixels, so it is exact at any scale and on any taskbar edge.
    /// </summary>
    public void ShowNear(PixelRect? icon)
    {
        var anchor = icon ?? new PixelRect(0, 0, 1, 1);
        if (icon is null)
        {
            var primary = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
            anchor = FlyoutPlacement.CornerIcon(new PixelRect(primary.Left, primary.Top, primary.Right, primary.Bottom));
        }

        Opacity = 0;
        if (!IsVisible)
        {
            Show();
        }

        // Placed twice: the first move may carry the window to a monitor of another scale, which resizes it.
        Place(anchor);
        UpdateLayout();
        Place(anchor);
        Opacity = 1;
        Activate();
        // No row is focused until a key is pressed, so a click on the icon does not draw a focus ring; Down or Tab moves to the first row.
        Focus();
    }

    public void HideFlyout()
    {
        PauseMenu.IsOpen = false;
        if (IsVisible)
        {
            LastHiddenUtc = DateTime.UtcNow;
            Hide();
        }
    }

    private void Place(PixelRect icon)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var (monitor, work, scale) = NativeMethods.GetMonitorAt(icon.CenterX, icon.CenterY);
        if (NativeMethods.GetWindowPixels(handle) is not { } window)
        {
            return;
        }

        // The window is the card plus a transparent margin for its shadow: place the card, then move the window out by the margin.
        var margin = (int)Math.Round(ShadowMargin * scale);
        var (x, y) = FlyoutPlacement.Place(
            monitor, work, icon, (window.Width - (2 * margin), window.Height - (2 * margin)), (int)Math.Round(GapFromTaskbar * scale));
        NativeMethods.MoveTopmost(handle, x - margin, y - margin);
    }

    private void OnPauseMenuToggled(object? sender, EventArgs e)
    {
        if (_pauseRow is not null)
        {
            _pauseRow.Tag = PauseMenu.IsOpen ? "open" : null;
        }
    }

    private void BuildRows(TrayFlyoutViewModel view)
    {
        Items.Children.Clear();
        _rows.Clear();
        _pauseRow = null;
        PauseMenu.IsOpen = false;
        foreach (var entry in view.Entries)
        {
            if (entry.Item is not { } item)
            {
                var line = new Border { Height = 1, Margin = new Thickness(10, 4, 10, 4) };
                line.SetResourceReference(Border.BackgroundProperty, "Border");
                Items.Children.Add(line);
                continue;
            }

            var row = MakeRow(item);
            row.Click += (_, _) => OnRowChosen(item);
            row.MouseEnter += (_, _) =>
            {
                if (item.Action != FlyoutAction.Pause)
                {
                    PauseMenu.IsOpen = false;
                }
                else
                {
                    OpenPauseMenu(focus: false);
                }
            };
            if (item.Action == FlyoutAction.Pause)
            {
                _pauseRow = row;
                PauseMenu.PlacementTarget = row;
            }

            _rows.Add(row);
            Items.Children.Add(row);
        }
    }

    private Button MakeRow(FlyoutItem item)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        UIElement icon = item.GlyphKind is { } kind
            ? new Glyph(kind)
            : new Border { Width = 16 };
        if (icon is Glyph glyph)
        {
            glyph.SetResourceReference(Glyph.ForegroundProperty, item.Emphasis ? "AccentText" : "TextMuted");
        }

        grid.Children.Add(icon);

        var text = new TextBlock { Text = item.Text, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (item.Emphasis)
        {
            text.FontWeight = FontWeights.SemiBold;
        }

        if (item.Muted)
        {
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        }

        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        if (item.HasSubmenu)
        {
            var chevron = new Glyph("cright", 14);
            chevron.SetResourceReference(Glyph.ForegroundProperty, "TextMuted");
            Grid.SetColumn(chevron, 2);
            grid.Children.Add(chevron);
        }
        else if (item.Right is { Length: > 0 } right)
        {
            var note = new TextBlock { Text = right, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            note.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            Grid.SetColumn(note, 2);
            grid.Children.Add(note);
        }

        var button = new Button { Content = grid, Style = (Style)Resources["FlyoutRow"] };
        AutomationProperties.SetName(button, item.AccessibleName);
        return button;
    }

    private void BuildPauseRows()
    {
        (PauseChoice Choice, string Text)[] choices =
        [
            (PauseChoice.UntilResumed, TrayFlyoutViewModel.PauseUntilResumedText),
            (PauseChoice.OneHour, TrayFlyoutViewModel.PauseOneHourText),
            (PauseChoice.UntilTomorrow, TrayFlyoutViewModel.PauseUntilTomorrowText),
        ];
        foreach (var (choice, text) in choices)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var label = new TextBlock { Text = text, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);

            var button = new Button { Content = grid, Style = (Style)Resources["FlyoutRow"] };
            AutomationProperties.SetName(button, text);
            button.Click += (_, _) =>
            {
                HideFlyout();
                PauseChosen?.Invoke(choice);
            };
            _pauseRows.Add(button);
            PauseItems.Children.Add(button);
        }
    }

    private void OnRowChosen(FlyoutItem item)
    {
        if (item.Action == FlyoutAction.Pause)
        {
            OpenPauseMenu(focus: true);
            return;
        }

        HideFlyout();
        ActionChosen?.Invoke(item.Action);
    }

    private void OpenPauseMenu(bool focus)
    {
        if (_pauseRow is null)
        {
            return;
        }

        PauseMenu.IsOpen = true;
        if (focus)
        {
            Dispatcher.BeginInvoke(() => _pauseRows[0].Focus(), System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var inPause = PauseMenu.IsOpen && _pauseRows.Any(b => b.IsKeyboardFocused);
        var list = inPause ? _pauseRows : _rows;
        switch (e.Key)
        {
            case Key.Escape:
                if (inPause)
                {
                    PauseMenu.IsOpen = false;
                    _pauseRow?.Focus();
                }
                else
                {
                    HideFlyout();
                }

                e.Handled = true;
                break;
            case Key.Down or Key.Up:
                Step(list, e.Key == Key.Down ? 1 : -1);
                e.Handled = true;
                break;
            case Key.Right when _pauseRow is { IsKeyboardFocused: true }:
                OpenPauseMenu(focus: true);
                e.Handled = true;
                break;
            case Key.Left when inPause:
                PauseMenu.IsOpen = false;
                _pauseRow?.Focus();
                e.Handled = true;
                break;
        }
    }

    private static void Step(List<Button> list, int direction)
    {
        if (list.Count == 0)
        {
            return;
        }

        var current = list.FindIndex(b => b.IsKeyboardFocused);
        var next = current < 0 ? (direction > 0 ? 0 : list.Count - 1) : (current + direction + list.Count) % list.Count;
        list[next].Focus();
    }

    private static string DotKey(FlyoutDot dot) => dot switch
    {
        FlyoutDot.Success => "Success",
        FlyoutDot.Accent => "Accent",
        FlyoutDot.Warning => "Warning",
        FlyoutDot.Danger => "Danger",
        _ => "TextMuted",
    };
}
