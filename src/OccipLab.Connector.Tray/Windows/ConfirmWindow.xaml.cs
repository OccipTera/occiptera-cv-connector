using System.Windows;
using OccipLab.Connector.Tray.Theming;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// A themed confirmation (the mocks' <c>confirm-dialogs-*.png</c>): an icon and a question, one sentence, Cancel and the action. Cancel is the Esc key
/// and the close box; the action is the default button, in the danger style when it cannot be undone. Used by the flyout's "Stop the current run" and by
/// the main window for stopping a job, forcing a stop and detaching.
/// </summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(ThemeService theme, string title, string message, string confirmText, bool danger = false, string glyph = "cstop", bool showCancel = true, string? confirmGlyph = null)
    {
        InitializeComponent();
        CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        theme.Attach(this);
        TitleText.Text = title;
        SetMessage(message);
        StateGlyph.Kind = glyph;
        StateGlyph.SetResourceReference(Controls.Glyph.ForegroundProperty, danger ? "Danger" : "Warning");
        if (confirmGlyph is null)
        {
            ConfirmButton.Content = confirmText;
        }
        else
        {
            var content = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            content.Children.Add(new Controls.Glyph(confirmGlyph, 14) { VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new System.Windows.Controls.TextBlock { Text = confirmText, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            ConfirmButton.Content = content;
        }

        if (danger)
        {
            ConfirmButton.Style = (Style)FindResource("DangerButton");
        }

        System.Windows.Automation.AutomationProperties.SetName(ConfirmButton, confirmText);
        ConfirmButton.Click += (_, _) => DialogResult = true;
    }

    /// <summary>The sentence, with a job's name between typographic quotes in the text colour (the mocks' &lt;q&gt;).</summary>
    private void SetMessage(string message)
    {
        var open = message.IndexOf('“', StringComparison.Ordinal);
        var close = message.IndexOf('”', StringComparison.Ordinal);
        if (open < 0 || close < open)
        {
            MessageText.Text = message;
            return;
        }

        MessageText.Inlines.Add(new System.Windows.Documents.Run(message[..open]));
        var quoted = new System.Windows.Documents.Run(message[open..(close + 1)]);
        quoted.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text");
        MessageText.Inlines.Add(quoted);
        MessageText.Inlines.Add(new System.Windows.Documents.Run(message[(close + 1)..]));
    }

    /// <summary>Asks one of the window's confirmations (<see cref="OccipLab.Connector.Presentation.ConfirmTexts"/>) and returns true when the person chose the action.</summary>
    public static bool Ask(ThemeService theme, Window? owner, OccipLab.Connector.Presentation.ConfirmText text)
    {
        var window = new ConfirmWindow(theme, text.Title, text.Message, text.ConfirmButton, text.Danger, text.Glyph, confirmGlyph: text.ConfirmGlyph);
        if (owner is not null && owner.IsVisible)
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        return window.ShowDialog() == true;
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
