using System.Windows;
using System.Windows.Controls;
using FoundryConnector.Tray.Theming;

namespace FoundryConnector.Tray.Windows;

/// <summary>
/// The connector's main window. In this step it is a themed, empty window (design 25 section 1): the window's content, built from
/// <c>MainWindowViewModel</c>, goes into <see cref="Body"/> in the next step. Closing it hides the window and keeps the tray: the tray's "Open
/// Foundry Connector" and a second start of the program bring it back.
/// </summary>
public partial class MainWindow : Window
{
    private bool _closing;

    public MainWindow(ThemeService theme)
    {
        InitializeComponent();
        Theme = theme;
        theme.Attach(this);
    }

    /// <summary>The theme service the window is attached to, for the dialogs it opens.</summary>
    public ThemeService Theme { get; }

    /// <summary>The root of the window's content (a grid the next step fills).</summary>
    public Grid Body => ContentRoot;

    /// <summary>Shows the window, restores it when it is minimised, and brings it to the front.</summary>
    public void ShowOrActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // A window raised from a background process may only flash in the taskbar; toggling Topmost brings it to the front without keeping it there.
        Topmost = true;
        Topmost = false;
        Activate();
        Focus();
    }

    /// <summary>Really closes the window (the tray is quitting); an ordinary close only hides it.</summary>
    public void CloseForExit()
    {
        _closing = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closing)
        {
            e.Cancel = true;
            Hide();
        }

        base.OnClosing(e);
    }
}
