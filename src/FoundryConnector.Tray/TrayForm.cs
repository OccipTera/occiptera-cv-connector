using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FoundryConnector.Tray;

/// <summary>
/// The tray (04 section 2a): a <see cref="NotifyIcon"/> whose icon, tooltip and menu are the <see cref="TrayStatusViewModel"/> of
/// the service's status, refreshed on a timer. Thin: the words and the decisions are in the view model and the controller; this
/// form only draws and wires the mouse. The state is never told by colour alone: the tooltip and the menu say it in words.
/// </summary>
public sealed class TrayForm : Form
{
    /// <summary>How often the tray asks the service for its status.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly TrayController _controller;
    private readonly string? _webUrl;
    private readonly NotifyIcon _notifyIcon = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = (int)RefreshInterval.TotalMilliseconds };
    private readonly ToolStripMenuItem _stateItem = new();
    private readonly ToolStripMenuItem _pauseItem = new();
    private readonly ToolStripMenuItem _resumeItem = new();
    private readonly ToolStripMenuItem _stopItem = new();
    private readonly ToolStripMenuItem _pairItem = new();
    private readonly ToolStripMenuItem _openFoundryItem = new();
    private readonly ToolStripMenuItem _logsItem = new();
    private readonly ToolStripMenuItem _checksItem = new();
    private readonly ToolStripMenuItem _quitItem = new();

    private bool _attentionNotified;
    private bool _refreshing;

    public TrayForm(TrayController controller, string? webUrl = null)
    {
        _controller = controller;
        _webUrl = webUrl;
        ShowInTaskbar = false;
        Visible = false;

        _stateItem.Enabled = false;
        _stateItem.Font = new Font(_stateItem.Font, FontStyle.Bold);

        _pauseItem.Text = "Pause new work";
        var pauseUntilResume = new ToolStripMenuItem("Until I resume");
        pauseUntilResume.Click += async (_, _) => await _controller.PauseUntilResumedAsync(CancellationToken.None);
        var pauseOneHour = new ToolStripMenuItem("For 1 hour");
        pauseOneHour.Click += async (_, _) => await _controller.PauseOneHourAsync(CancellationToken.None);
        var pauseTomorrow = new ToolStripMenuItem("Until tomorrow");
        pauseTomorrow.Click += async (_, _) => await _controller.PauseUntilTomorrowAsync(CancellationToken.None);
        _pauseItem.DropDownItems.AddRange(new ToolStripItem[] { pauseUntilResume, pauseOneHour, pauseTomorrow });

        _resumeItem.Text = "Resume";
        _resumeItem.Click += async (_, _) => await _controller.ResumeAsync(CancellationToken.None);

        _stopItem.Text = "Stop the current run…";
        _stopItem.Click += async (_, _) =>
        {
            var confirm = MessageBox.Show(this,
                "Stop the run that is going now? It ends as stopped by you, and the web app offers to run it again.",
                TrayStatusViewModel.AppTitle,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm == DialogResult.Yes)
            {
                await _controller.StopCurrentRunAsync(CancellationToken.None);
            }
        };

        _pairItem.Text = "Pair this computer";
        _pairItem.Click += (_, _) =>
        {
            using var form = new PairingForm(_controller, _webUrl);
            form.ShowDialog(this);
        };

        _openFoundryItem.Text = "Open Foundry";
        _openFoundryItem.Click += (_, _) =>
        {
            if ((_controller.WebUrl ?? _webUrl) is { Length: > 0 } openAddress)
            {
                SafeLaunch.OpenAddress(openAddress);
            }
        };

        _logsItem.Text = "Show logs";
        _logsItem.Click += async (_, _) =>
        {
            try
            {
                var folder = await _controller.GetLogsFolderAsync(CancellationToken.None);
                SafeLaunch.OpenFolder(folder);
            }
            catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
            {
                MessageBox.Show(this, ex.Message, TrayStatusViewModel.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };

        _checksItem.Text = "Run checks";
        _checksItem.Click += async (_, _) =>
        {
            try
            {
                var checks = await _controller.RunChecksAsync(CancellationToken.None);
                var status = await _controller.GetStatusAsync(CancellationToken.None);
                using var form = new ChecksForm(status.MachineName, status.ConnectorVersion, checks);
                form.ShowDialog(this);
            }
            catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
            {
                MessageBox.Show(this, ex.Message, TrayStatusViewModel.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };

        _quitItem.Text = "Quit tray (the connector keeps running)";
        _quitItem.Click += (_, _) => Close();

        _menu.Items.Add(_stateItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(_resumeItem);
        _menu.Items.Add(_stopItem);
        _menu.Items.Add(_pairItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_openFoundryItem);
        _menu.Items.Add(_logsItem);
        _menu.Items.Add(_checksItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_quitItem);

        _notifyIcon.ContextMenuStrip = _menu;
        _notifyIcon.Visible = true;

        _timer.Tick += async (_, _) => await RefreshAsync();
        // The form is never shown (see SetVisibleCore), so its Shown event never comes: the first refresh waits for its window handle.
        HandleCreated += (_, _) => BeginInvoke(async () => await RefreshAsync());
        _timer.Start();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var view = await _controller.RefreshAsync(CancellationToken.None);
            ApplyView(view);
        }
        catch
        {
            // The pipe failed in a way the controller did not name: keep the last view; the next tick tries again.
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void ApplyView(TrayStatusViewModel view)
    {
        _notifyIcon.Icon = TrayIconFactory.Create(view.Icon);
        _notifyIcon.Text = view.Tooltip;
        _stateItem.Text = $"{TrayStatusViewModel.AppTitle} - {view.StateLabel}: {view.StateDetail}";
        _pauseItem.Visible = view.Menu.CanPause;
        _resumeItem.Visible = view.Menu.CanResume;
        _stopItem.Visible = view.Menu.CanStopCurrentRun;
        _pairItem.Visible = view.Menu.CanPair;
        _openFoundryItem.Visible = view.Menu.CanOpenFoundry;
        _logsItem.Visible = view.Menu.CanShowLogs;
        _checksItem.Visible = view.Menu.CanRunChecks;
        _quitItem.Visible = view.Menu.CanQuit;

        // Toasts only for needs attention (04 section 2a), once per spell, and "run finished" toasts are off by default.
        if (view.NeedsAttention && !_attentionNotified)
        {
            _attentionNotified = true;
            _notifyIcon.BalloonTipTitle = $"{TrayStatusViewModel.AppTitle}: needs attention";
            _notifyIcon.BalloonTipText = view.StateDetail;
            _notifyIcon.ShowBalloonTip(5000);
        }
        else if (!view.NeedsAttention)
        {
            _attentionNotified = false;
        }
    }

    /// <summary>
    /// Application.Run(form) shows the form it is given, whatever Visible was set to in the constructor, and this one has nothing to show:
    /// it only owns the notification icon and the menu. Without this the first run put an empty window on the screen (and, started by the
    /// installer, held the installation until the window was closed).
    /// </summary>
    protected override void SetVisibleCore(bool value)
    {
        if (!IsHandleCreated)
        {
            CreateHandle();
        }

        base.SetVisibleCore(false);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _timer.Dispose();
        base.OnFormClosed(e);
    }
}
