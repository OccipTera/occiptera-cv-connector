using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray.Controls;
using OccipLab.Connector.Tray.Theming;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// The checks window (04 section 2a, the owner's "Run checks" mock): each check with its result, and its fix in words when it failed. Thin: the words
/// are in <see cref="ChecksViewModel"/>. "Check again" runs the checks once more through <c>checkAgain</c> and redraws; "Copy the report" puts the
/// result on the clipboard as text.
/// </summary>
public partial class ChecksWindow : Window
{
    private readonly Func<Task<ChecksViewModel>>? _checkAgain;
    private ChecksViewModel _view;

    public ChecksWindow(ThemeService theme, ChecksViewModel view, Func<Task<ChecksViewModel>>? checkAgain = null)
    {
        _view = view;
        _checkAgain = checkAgain;
        InitializeComponent();
        theme.Attach(this);
        AgainButton.Visibility = checkAgain is null ? Visibility.Collapsed : Visibility.Visible;
        AgainButton.Click += async (_, _) => await CheckAgainAsync();
        CloseButton.Click += (_, _) => Close();
        CopyLink.Click += (_, _) => CopyReport();
        if (checkAgain is null)
        {
            CloseButton.IsDefault = true;
        }

        Render();
    }

    /// <summary>The checks as plain text, for the clipboard.</summary>
    public static string ReportText(ChecksViewModel view)
    {
        var text = new StringBuilder();
        text.AppendLine(view.Heading).AppendLine(view.MachineLine);
        foreach (var row in view.Rows)
        {
            text.Append(row.Passed ? "Passed: " : "Needs action: ").Append(row.Name);
            if (!string.IsNullOrEmpty(row.Fix))
            {
                text.Append(" - ").Append(row.Fix);
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    private async Task CheckAgainAsync()
    {
        if (_checkAgain is null)
        {
            return;
        }

        AgainButton.IsEnabled = false;
        try
        {
            _view = await _checkAgain();
            Render();
        }
        catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
        {
            MachineText.Text = ex.Message;
        }
        finally
        {
            AgainButton.IsEnabled = true;
        }
    }

    private void CopyReport()
    {
        try
        {
            Clipboard.SetText(ReportText(_view));
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another program holds the clipboard; the person can try again.
        }
    }

    private void Render()
    {
        HeadingText.Text = _view.Heading;
        MachineText.Text = _view.MachineLine;
        RowsPanel.Children.Clear();
        foreach (var row in _view.Rows)
        {
            RowsPanel.Children.Add(MakeRow(row));
        }
    }

    private static Border MakeRow(CheckRow row)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new Glyph(row.Passed ? "check" : "talert", 20) { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        icon.SetResourceReference(Glyph.ForegroundProperty, row.Passed ? "Success" : "Warning");
        grid.Children.Add(icon);

        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = row.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(row.Fix))
        {
            var fix = new TextBlock { Text = row.Fix, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            fix.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            text.Children.Add(fix);
        }

        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var border = new Border { Padding = new Thickness(0, 11, 0, 11), BorderThickness = new Thickness(0, 1, 0, 0), Child = grid };
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        if (!row.Passed)
        {
            // The row that needs action takes the warning tint and reaches past the text column, as in the mock.
            border.Margin = new Thickness(-16, 0, -16, 0);
            border.Padding = new Thickness(16, 11, 16, 11);
            border.SetResourceReference(Border.BackgroundProperty, "WarningSoft");
        }

        AutomationProperties.SetName(border, row.Passed ? $"Passed: {row.Name}" : $"Needs action: {row.Name}");
        return border;
    }
}
