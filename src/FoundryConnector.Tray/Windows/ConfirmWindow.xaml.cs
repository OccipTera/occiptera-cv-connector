using System.Windows;
using FoundryConnector.Tray.Theming;

namespace FoundryConnector.Tray.Windows;

/// <summary>
/// A themed confirmation (the mocks' <c>confirm-dialogs-*.png</c>): an icon and a question, one sentence, Cancel and the action. Cancel is the Esc key
/// and the close box; the action is the default button, in the danger style when it cannot be undone. Used by the flyout's "Stop the current run" and by
/// the main window for stopping a job, forcing a stop and detaching.
/// </summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(ThemeService theme, string title, string message, string confirmText, bool danger = false, string glyph = "cstop", bool showCancel = true)
    {
        InitializeComponent();
        CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        theme.Attach(this);
        TitleText.Text = title;
        MessageText.Text = message;
        StateGlyph.Kind = glyph;
        StateGlyph.SetResourceReference(Controls.Glyph.ForegroundProperty, danger ? "Danger" : "Warning");
        ConfirmButton.Content = confirmText;
        if (danger)
        {
            ConfirmButton.Style = (Style)FindResource("DangerButton");
        }

        System.Windows.Automation.AutomationProperties.SetName(ConfirmButton, confirmText);
        ConfirmButton.Click += (_, _) => DialogResult = true;
    }

    /// <summary>Tells the person something in the same window, with one button.</summary>
    public static void Inform(ThemeService theme, Window? owner, string title, string message)
    {
        var window = new ConfirmWindow(theme, title, message, "OK", danger: false, glyph: "info", showCancel: false);
        if (owner is not null && owner.IsVisible)
        {
            window.Owner = owner;
        }

        window.ShowDialog();
    }

    /// <summary>Asks the question and returns true when the person chose the action.</summary>
    public static bool Ask(ThemeService theme, Window? owner, string title, string message, string confirmText, bool danger = false, string glyph = "cstop")
    {
        var window = new ConfirmWindow(theme, title, message, confirmText, danger, glyph);
        if (owner is not null && owner.IsVisible)
        {
            window.Owner = owner;
        }

        return window.ShowDialog() == true;
    }
}
