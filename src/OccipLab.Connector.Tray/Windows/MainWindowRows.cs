using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray.Controls;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// One GPU row of the Resources card (<c>main-window-*.png</c>): the tile, the name and its detail, the status in words, and the "Use for OccipLab jobs" switch.
/// The row is built once for a GPU and <see cref="Update"/>d in place on every tick, so the switch keeps its focus and nothing flickers.
/// </summary>
internal sealed class GpuRowView : Border
{
    private readonly Border _tile = Ui.Tile("cpu");
    private readonly StackPanel _main = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _name = Ui.Text(semibold: true);
    private readonly TextBlock _detail = Ui.Text(size: 12.5, brush: "TextMuted");
    private readonly TextBlock _note = Ui.Text(size: 12.5, brush: "TextMuted", wrap: true);
    private readonly Glyph _statusIcon = Ui.Icon("ccheck");
    private readonly TextBlock _status = Ui.Text(size: 13, semibold: true);
    private readonly ToggleButton _switch = new() { Style = (Style)Application.Current.FindResource("ToggleSwitch") };
    private readonly TextBlock _switchWord = Ui.Text(size: 13, semibold: true);

    public GpuRowView()
    {
        var grid = Ui.Columns(Ui.Auto, Ui.Star, Ui.Px(170), Ui.Px(215));
        Ui.In(grid, _tile, 0);

        _main.Margin = new Thickness(12, 0, 12, 0);
        _main.Children.Add(_name);
        _main.Children.Add(_detail);
        _note.Visibility = Visibility.Collapsed;
        _main.Children.Add(_note);
        Ui.In(grid, _main, 1);

        var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        status.Children.Add(_statusIcon);
        _status.Margin = new Thickness(6, 0, 0, 0);
        status.Children.Add(_status);
        Ui.In(grid, status, 2);

        var switchPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        switchPanel.Children.Add(Ui.Text("Use for OccipLab jobs", 12.5, brush: "TextMuted"));
        _switch.Margin = new Thickness(8, 0, 8, 0);
        _switch.VerticalAlignment = VerticalAlignment.Center;
        switchPanel.Children.Add(_switch);
        _switchWord.Width = 24;
        switchPanel.Children.Add(_switchWord);
        Ui.In(grid, switchPanel, 3);

        _switch.Click += (_, _) =>
        {
            // The switch shows what the service says, never what was clicked: it goes back at once, and the next status turns it.
            var wanted = _switch.IsChecked == true;
            _switch.IsChecked = Row?.IsOn ?? false;
            SwitchRequested?.Invoke(this, wanted);
        };

        BorderThickness = new Thickness(0, 1, 0, 0);
        SetResourceReference(BorderBrushProperty, "Border");
        MinHeight = 52;
        Padding = new Thickness(16, 9, 16, 9);
        Child = grid;
    }

    /// <summary>The user flipped the switch: the row, and the state they asked for.</summary>
    public event Action<GpuRowView, bool>? SwitchRequested;

    public GpuRow? Row { get; private set; }

    public void Update(GpuRow row)
    {
        Row = row;
        _name.Text = row.Name;
        _detail.Text = row.Detail;
        _note.Text = row.Note ?? string.Empty;
        _note.Visibility = row.Note is null ? Visibility.Collapsed : Visibility.Visible;
        _status.Text = row.StatusWord;
        var brush = Ui.StatusBrush(row.StatusKey);
        Ui.SetBrush(_status, brush);
        Ui.SetBrush(_statusIcon, brush);
        _statusIcon.Kind = row.StatusKey switch { "use" => "activity", "off" => "power", "apps" => "talert", _ => "ccheck" };
        _switch.IsChecked = row.IsOn;
        _switchWord.Text = row.IsOn ? "On" : "Off";
        _tile.Opacity = _main.Opacity = row.IsOn ? 1 : 0.6;
        _switch.IsEnabled = row.Uuid is not null;
        AutomationProperties.SetName(_switch, $"Use for OccipLab jobs: {row.Name}");
        AutomationProperties.SetHelpText(_switch, row.StatusWord);
    }
}

/// <summary>One job row of the "Jobs on this computer" card: its kind, the name and stage, the progress, when it started and Stop or Force stop now.</summary>
internal sealed class JobRowView : Border
{
    private readonly Border _tile = Ui.Tile("crosshair", 28, 14);
    private readonly TextBlock _kind = Ui.Text(size: 13, semibold: true);
    private readonly TextBlock _name = Ui.Text(semibold: true);
    private readonly TextBlock _stage = Ui.Text(size: 12.5, brush: "TextMuted");
    private readonly ProgressBar _bar = new() { VerticalAlignment = VerticalAlignment.Center, Width = 100 };
    private readonly TextBlock _percent = Ui.Text(size: 12.5, semibold: true);
    private readonly Glyph _spinner = Ui.Icon("loader", 16, "Warning");
    private readonly TextBlock _stopping = Ui.Text("Stopping", 12.5, semibold: true, brush: "Warning");
    private readonly StackPanel _progress = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _stoppingPanel = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _started = Ui.Text(size: 12, brush: "TextMuted");
    private readonly Button _stop = Ui.SmallButton("Stop");
    private readonly Button _force = Ui.SmallButton("Force stop now", danger: true);
    private string _barKind = "normal";

    public JobRowView()
    {
        var grid = Ui.Columns(Ui.Px(132), Ui.Star, Ui.Px(156), Ui.Px(92), Ui.Px(120));

        var kind = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        kind.Children.Add(_tile);
        _kind.Margin = new Thickness(8, 0, 0, 0);
        kind.Children.Add(_kind);
        Ui.In(grid, kind, 0);

        var main = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        main.Children.Add(_name);
        main.Children.Add(_stage);
        Ui.In(grid, main, 1);

        _percent.Margin = new Thickness(8, 0, 0, 0);
        _progress.Children.Add(_bar);
        _progress.Children.Add(_percent);
        _spinner.Margin = new Thickness(0, 0, 6, 0);
        Ui.Spin(_spinner);
        _stoppingPanel.Children.Add(_spinner);
        _stoppingPanel.Children.Add(_stopping);
        var progressHost = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        progressHost.Children.Add(_progress);
        progressHost.Children.Add(_stoppingPanel);
        Ui.In(grid, progressHost, 2);

        Ui.In(grid, _started, 3);

        var buttons = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(_stop);
        buttons.Children.Add(_force);
        Ui.In(grid, buttons, 4);

        _stop.Click += (_, _) => StopRequested?.Invoke(this, false);
        _force.Click += (_, _) => StopRequested?.Invoke(this, true);

        BorderThickness = new Thickness(0, 1, 0, 0);
        SetResourceReference(BorderBrushProperty, "Border");
        MinHeight = 52;
        Padding = new Thickness(16, 9, 16, 9);
        Child = grid;
    }

    /// <summary>Stop (false) or Force stop now (true) was chosen; the window confirms first.</summary>
    public event Action<JobRowView, bool>? StopRequested;

    public JobRow? Row { get; private set; }

    public void Update(JobRow row)
    {
        Row = row;
        _kind.Text = row.KindWord;
        ((Glyph)_tile.Child).Kind = row.KindWord switch { "Re-anchoring" => "anchor", "Training" => "cap", _ => "crosshair" };
        _name.Text = row.Name;
        _stage.Text = row.Stage;
        _started.Text = row.Started;

        _progress.Visibility = row.IsStopping ? Visibility.Collapsed : Visibility.Visible;
        _stoppingPanel.Visibility = row.IsStopping ? Visibility.Visible : Visibility.Collapsed;
        if (!row.IsStopping)
        {
            var kind = row.Percent is null ? "indeterminate" : row.IsPreparing ? "striped" : "normal";
            if (kind != _barKind)
            {
                _barKind = kind;
                Ui.StyleBar(_bar, kind);
            }

            _bar.Value = row.Percent ?? 0;
            _percent.Text = Format.Percent(row.Percent);
            _percent.Visibility = row.Percent is null ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(_bar, $"{row.KindWord} {row.Name} progress");
            AutomationProperties.SetHelpText(_bar, _percent.Text);
        }

        _stop.Visibility = row.CanStop ? Visibility.Visible : Visibility.Collapsed;
        _force.Visibility = row.CanForceStop ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_stop, $"Stop {row.KindWord} {row.Name}");
        AutomationProperties.SetName(_force, $"Force stop {row.KindWord} {row.Name} now");
    }
}

/// <summary>One runtime row of the Runtimes card: its name, the download state in words, and Download or the progress of the download.</summary>
internal sealed class RuntimeRowView : Border
{
    private readonly TextBlock _name = Ui.Text(semibold: true);
    private readonly Glyph _statusIcon = Ui.Icon("ccheck", 14);
    private readonly TextBlock _status = Ui.Text(size: 12.5);
    private readonly Button _download = Ui.SmallButton("Download");
    private readonly ProgressBar _bar = new() { VerticalAlignment = VerticalAlignment.Center, Width = 150 };
    private string _barKind = "normal";

    public RuntimeRowView()
    {
        var grid = Ui.Columns(Ui.Auto, Ui.Star, Ui.Px(160));
        Ui.In(grid, Ui.Tile("download"), 0);

        var main = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
        main.Children.Add(_name);
        var statusLine = new StackPanel { Orientation = Orientation.Horizontal };
        statusLine.Children.Add(_statusIcon);
        _status.Margin = new Thickness(6, 0, 0, 0);
        statusLine.Children.Add(_status);
        main.Children.Add(statusLine);
        Ui.In(grid, main, 1);

        var action = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        action.Children.Add(_download);
        action.Children.Add(_bar);
        Ui.In(grid, action, 2);

        _download.Click += (_, _) => DownloadRequested?.Invoke(this);

        BorderThickness = new Thickness(0, 1, 0, 0);
        SetResourceReference(BorderBrushProperty, "Border");
        MinHeight = 52;
        Padding = new Thickness(16, 9, 16, 9);
        Child = grid;
    }

    public event Action<RuntimeRowView>? DownloadRequested;

    public RuntimeRow? Row { get; private set; }

    public void Update(RuntimeRow row)
    {
        Row = row;
        _name.Text = row.Name;
        _status.Text = row.StatusText;
        var brush = Ui.StatusBrush(row.StatusKey);
        Ui.SetBrush(_status, brush);
        Ui.SetBrush(_statusIcon, brush);
        _statusIcon.Kind = row.StatusKey switch { "ready" => "ccheck", "failed" => "calert", "paused" => "cpause", _ => "download" };

        _download.Visibility = row.CanDownload ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_download, $"Download {row.Name}");
        _bar.Visibility = row.Percent is null ? Visibility.Collapsed : Visibility.Visible;
        if (row.Percent is { } percent)
        {
            var kind = row.StatusKey == "paused" ? "paused" : "normal";
            if (kind != _barKind)
            {
                _barKind = kind;
                Ui.StyleBar(_bar, "normal", kind == "paused" ? "TextMuted" : null);
            }

            _bar.Value = percent;
            AutomationProperties.SetName(_bar, $"{row.Name} download progress");
            AutomationProperties.SetHelpText(_bar, Format.Percent(percent));
        }
    }
}
