using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using OccipLab.Connector.Tray.Controls;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// A small themed menu card under a button (the main window's More and Pause menus, <c>main-window-menu.png</c> and <c>main-window-pause-menu.png</c>): rows of an
/// icon and words, separators, and any row of its own. It closes with a click outside it, Esc, or choosing a row; the arrow keys move between rows.
/// </summary>
internal sealed class MenuPopup
{
    private const double ShadowMargin = 12;

    private readonly Popup _popup = new()
    {
        AllowsTransparency = true,
        StaysOpen = false,
        PopupAnimation = PopupAnimation.None,
        Placement = PlacementMode.Bottom,
    };

    private readonly StackPanel _items = new();
    private readonly double _width;
    private DateTime _closedUtc = DateTime.MinValue;

    public MenuPopup(double width, string accessibleName)
    {
        _width = width;
        var card = new Border { Width = width, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(0, 4, 0, 4), Margin = new Thickness(ShadowMargin) };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        card.Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 8, Direction = 270, Opacity = 0.25, Color = (Color)Application.Current.FindResource("ShadowColor") };
        card.Child = _items;
        KeyboardNavigation.SetDirectionalNavigation(_items, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetName(card, accessibleName);
        _popup.Child = card;
        _popup.Closed += (_, _) =>
        {
            _closedUtc = DateTime.UtcNow;
            Closed?.Invoke();
        };
    }

    public event Action? Closed;

    public bool IsOpen => _popup.IsOpen;

    /// <summary>True when the menu closed a moment ago: the click that closed it (on its own button) must not open it again.</summary>
    public bool JustClosed => DateTime.UtcNow - _closedUtc < TimeSpan.FromMilliseconds(250);

    public Button AddItem(string glyph, string text, Action click, bool danger = false)
    {
        var grid = Ui.Columns(Ui.Px(16), Ui.Star);
        Ui.In(grid, Ui.Icon(glyph, 16, danger ? "Danger" : "TextMuted"), 0);
        var label = Ui.Text(text, 13, brush: danger ? "Danger" : "Text");
        label.Margin = new Thickness(10, 0, 0, 0);
        Ui.In(grid, label, 1);

        var button = new Button { Content = grid, Style = (Style)Application.Current.FindResource("MenuRow") };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) =>
        {
            Close();
            click();
        };
        _items.Children.Add(button);
        return button;
    }

    /// <summary>A row that is not a button (the Theme row with its segmented choice): the host builds it.</summary>
    public void AddRow(UIElement row) => _items.Children.Add(row);

    public void AddSeparator()
    {
        var line = new Border { Height = 1, Margin = new Thickness(10, 4, 10, 4) };
        line.SetResourceReference(Border.BackgroundProperty, "Border");
        _items.Children.Add(line);
    }

    /// <summary>Opens the menu under <paramref name="target"/>, its right edge on the button's (or its left edge on the button's).</summary>
    public void Open(FrameworkElement target, bool alignRight)
    {
        _popup.PlacementTarget = target;
        // A transparent popup is placed by its own window (shadow margin included), so these offsets were set by looking at the result: the card's right
        // edge (or left edge) on the button's, 6 px under it.
        _popup.HorizontalOffset = alignRight ? target.ActualWidth - _width : 0;
        _popup.VerticalOffset = 14 - ShadowMargin;
        _popup.IsOpen = true;
        // Opened with the keyboard, the first row takes the focus so the arrow keys work at once; opened with the mouse, no ring is drawn.
        if (System.Windows.Input.InputManager.Current.MostRecentInputDevice is System.Windows.Input.KeyboardDevice)
        {
            FocusFirst();
        }
    }

    private void FocusFirst()
    {
        _popup.Dispatcher.BeginInvoke(() => (_items.Children.OfType<Button>().FirstOrDefault(b => b.IsEnabled))?.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    public void Close() => _popup.IsOpen = false;
}
