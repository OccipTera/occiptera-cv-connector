using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OccipLab.Connector.Presentation.Setup;
using OccipLab.Connector.Tray.Controls;

namespace OccipLab.Connector.Setup;

/// <summary>
/// One frame for every page of setup. It shows exactly what the <see cref="SetupViewModel"/> holds and raises an event for each button; it decides nothing.
/// The tests render it in each state and both themes to compare with the mocks.
/// </summary>
internal sealed partial class SetupPageView : UserControl
{
    public SetupPageView()
    {
        InitializeComponent();
        LeftButton.Click += (_, _) => LeftClicked?.Invoke();
        LinkButton.Click += (_, _) => LinkClicked?.Invoke();
        SecondaryButton.Click += (_, _) => SecondaryClicked?.Invoke();
        PrimaryButton.Click += (_, _) => PrimaryClicked?.Invoke();
        BrowseButton.Click += (_, _) => BrowseClicked?.Invoke();
        Loaded += (_, _) => SpinTurn.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    public event Action? LeftClicked;

    public event Action? LinkClicked;

    public event Action? SecondaryClicked;

    public event Action? PrimaryClicked;

    public event Action? BrowseClicked;

    public event Action? FixClicked;

    /// <summary>The folder as typed on the options page.</summary>
    public string FolderText
    {
        get => FolderBox.Text;
        set => FolderBox.Text = value;
    }

    /// <summary>Draws the view model's current page. <paramref name="passive"/> (the progress-only window of <c>/passive</c>) hides the page's buttons except Cancel.</summary>
    public void Show(SetupViewModel view, bool passive = false)
    {
        var page = view.Page;
        var progress = page is SetupPage.Progress or SetupPage.Cancelling;

        TitleText.Text = view.Title;
        SetText(BodyText, view.Body);
        SetText(NoteText, view.Note);

        StepRow.Visibility = progress ? Visibility.Visible : Visibility.Collapsed;
        Bar.Visibility = progress ? Visibility.Visible : Visibility.Collapsed;
        StepText.Text = view.StepText;
        PercentText.Text = view.PercentText;
        Bar.Value = view.Percent;
        Bar.Foreground = (Brush)FindResource(page == SetupPage.Cancelling ? "TextMuted" : "Accent");

        var options = page == SetupPage.Options;
        FolderPanel.Visibility = options ? Visibility.Visible : Visibility.Collapsed;
        FolderLabel.Text = view.FolderLabel;
        BrowseButton.Content = view.BrowseLabel;
        if (options && FolderBox.Text != view.Folder && !FolderBox.IsKeyboardFocusWithin)
        {
            FolderBox.Text = view.Folder;
        }

        ShowIcon(page);
        ShowChecks(view);

        // The left side holds a button, or (on the pages that end setup) the version.
        SetButton(LeftButton, view.LeftLabel, view.CanCancel || page != SetupPage.Cancelling);
        FooterText.Text = view.Footer;
        FooterText.Visibility = view.LeftLabel is null ? Visibility.Visible : Visibility.Collapsed;
        SetButton(SecondaryButton, view.SecondaryLabel, true);
        SetButton(PrimaryButton, view.PrimaryLabel, true);
        SetLink(view.LinkLabel);

        if (passive)
        {
            // Progress only: no other button is on offer.
            SetButton(SecondaryButton, null, false);
            SetButton(PrimaryButton, null, false);
            SetLink(null);
        }
    }

    private static void SetText(TextBlock block, string text)
    {
        block.Text = text;
        block.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void SetButton(Button button, string? label, bool enabled)
    {
        button.Content = label;
        button.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
        button.IsEnabled = enabled;
    }

    private void SetLink(string? label)
    {
        LinkButton.Content = label;
        LinkButton.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The icon box: the app icon, or a state glyph in its soft colour (failed, cancelled, newer installed, files in use).</summary>
    private void ShowIcon(SetupPage page)
    {
        (string? Kind, string Soft, string Strong) look = page switch
        {
            SetupPage.Failed => ("calert", "DangerSoft", "Danger"),
            SetupPage.Cancelled or SetupPage.NewerInstalled => ("info", "AccentSoft", "AccentText"),
            SetupPage.FilesInUse => ("talert", "WarningSoft", "Warning"),
            _ => (null, "AccentSoft", "AccentText"),
        };

        IconBox.SetResourceReference(Border.BackgroundProperty, look.Soft);
        AppIcon.Visibility = look.Kind is null ? Visibility.Visible : Visibility.Collapsed;
        StateGlyph.Visibility = look.Kind is null ? Visibility.Collapsed : Visibility.Visible;
        if (look.Kind is not null)
        {
            StateGlyph.Kind = look.Kind;
            StateGlyph.SetResourceReference(Glyph.ForegroundProperty, look.Strong);
        }
    }

    private void ShowChecks(SetupViewModel view)
    {
        ChecksPanel.Children.Clear();
        ChecksPanel.Visibility = view.CheckRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var row in view.CheckRows)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            var glyph = new Glyph(row.Ok ? "check" : "talert", 20) { VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(Glyph.ForegroundProperty, row.Ok ? "Success" : "Warning");
            line.Children.Add(glyph);
            line.Children.Add(new TextBlock { Text = row.Text, FontSize = 15, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            if (row.Fix is not null)
            {
                var fix = new Button
                {
                    Content = row.Fix,
                    Style = (Style)FindResource("LinkButton"),
                    FontSize = 14,
                    Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                fix.Click += (_, _) => FixClicked?.Invoke();
                line.Children.Add(fix);
            }

            ChecksPanel.Children.Add(line);
        }
    }
}
