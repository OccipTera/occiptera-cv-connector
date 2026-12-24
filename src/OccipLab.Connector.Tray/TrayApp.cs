using System.Windows;
using System.Windows.Threading;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray.Flyout;
using OccipLab.Connector.Tray.Theming;
using OccipLab.Connector.Tray.Windows;
using Forms = System.Windows.Forms;

namespace OccipLab.Connector.Tray;

/// <summary>
/// The tray (04 section 2a), run by WPF: a <see cref="Forms.NotifyIcon"/> (WPF has none) whose icon and tooltip follow the service's status, and the
/// themed <see cref="TrayFlyoutWindow"/> a click opens. The words and decisions are in <see cref="TrayStatusViewModel"/>, <see cref="TrayFlyoutViewModel"/>
/// and <see cref="TrayController"/>; this class wires the mouse, the timer and the windows. The state is never told by colour alone.
/// </summary>
public sealed class TrayApp : IDisposable
{
    /// <summary>How often the tray asks the service for its status.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    // A click on the icon while the flyout is open first takes the focus away (the flyout hides itself) and then arrives as a click: inside this time it only closes.
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(300);

    private readonly TrayController _controller;
    private readonly ThemeService _theme;
    private readonly string? _webUrl;
    private readonly Forms.NotifyIcon _notifyIcon = new();
    private readonly DispatcherTimer _timer = new() { Interval = RefreshInterval };
    private readonly TrayFlyoutWindow _flyout = new();
    private MainWindow? _mainWindow;
    private PairingWindow? _pairingWindow;
    private ChecksWindow? _checksWindow;
    private TrayStatusViewModel? _view;
    private bool _attentionNotified;
    private bool _refreshing;
    private bool _disposed;

    public TrayApp(TrayController controller, ThemeService theme, string? webUrl = null)
    {
        _controller = controller;
        _theme = theme;
        _webUrl = webUrl;
        OpenDownloads = () => Fire(ShowDownloadsAsync);

        _flyout.ActionChosen += OnActionChosen;
        _flyout.PauseChosen += choice => Fire(() => PauseAsync(choice));

        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button is Forms.MouseButtons.Left or Forms.MouseButtons.Right)
            {
                Fire(ToggleFlyoutAsync);
            }
        };
        _notifyIcon.Icon = TrayIconFactory.Create(TrayIcon.ServiceNotRunning);
        _notifyIcon.Text = TrayStatusViewModel.ServiceNotRunning().Tooltip;
        _notifyIcon.Visible = true;

        _timer.Tick += (_, _) => Fire(RefreshAsync);
        _timer.Start();
        Fire(RefreshAsync);
    }

    /// <summary>What "Downloads" in the flyout does: opens the main window with its downloads popup open. A host may replace it.</summary>
    public Action OpenDownloads { get; set; }

    /// <summary>The main window, once it has been opened.</summary>
    public MainWindow? MainWindow => _mainWindow;

    /// <summary>The flyout, for the host that wants to place it itself.</summary>
    public TrayFlyoutWindow FlyoutWindow => _flyout;

    /// <summary>Opens the main window, or brings it forward if it is already open.</summary>
    public void ShowMainWindow()
    {
        EnsureMainWindow().ShowOrActivate();
    }

    /// <summary>
    /// <c>--pair</c>: the pairing dialog when the service says this computer is not paired, the main window when it is (or when the service does not answer,
    /// where the window says so).
    /// </summary>
    public void ShowPairingOrMainWindow() => Fire(ShowPairingOrMainWindowAsync);

    private async Task ShowPairingOrMainWindowAsync()
    {
        StatusDto? status = null;
        await StartServiceIfStoppedAsync();
        try
        {
            status = await _controller.GetStatusAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
        {
            // The main window explains that the service is not running.
        }

        if (PairLaunch.Choose(status) == PairLaunchTarget.PairingDialog)
        {
            ShowPairing();
        }
        else
        {
            ShowMainWindow();
        }
    }

    /// <summary>Opens the main window with the downloads popup open under the Downloads button.</summary>
    public Task ShowDownloadsAsync() => EnsureMainWindow().ShowDownloadsAsync();

    private MainWindow EnsureMainWindow() =>
        _mainWindow ??= new MainWindow(
            _theme,
            new MainWindowPresenter(_controller),
            new MainWindowHost(ShowPairing, () => Fire(ShowChecksAsync), () => Fire(ShowLogsAsync)));

    /// <summary>Shows the flyout beside the icon now (the click's own path), after asking the service for fresh state.</summary>
    public async Task ShowFlyoutAsync()
    {
        await RefreshAsync();
        _flyout.ShowNear(NativeMethods.GetTrayIconRect(_notifyIcon));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _flyout.HideFlyout();
        _flyout.Close();
        _pairingWindow?.Close();
        _checksWindow?.Close();
        _mainWindow?.CloseForExit();
    }

    private async Task ToggleFlyoutAsync()
    {
        if (_flyout.IsVisible)
        {
            _flyout.HideFlyout();
            return;
        }

        if (DateTime.UtcNow - _flyout.LastHiddenUtc < ReopenGuard)
        {
            return;
        }

        await ShowFlyoutAsync();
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
            _view = await _controller.RefreshAsync(CancellationToken.None);
            ApplyView(_view);
        }
        catch (Exception ex) when (ex is PipeCallFailedException or IOException or TimeoutException)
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
        _flyout.Update(new TrayFlyoutViewModel(view));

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

    private void OnActionChosen(FlyoutAction action)
    {
        switch (action)
        {
            case FlyoutAction.OpenWindow:
                ShowMainWindow();
                break;
            case FlyoutAction.Pair:
                ShowPairing();
                break;
            case FlyoutAction.Resume:
                Fire(async () =>
                {
                    await _controller.ResumeAsync(CancellationToken.None);
                    await RefreshAsync();
                });
                break;
            case FlyoutAction.StopRun:
                Fire(StopRunAsync);
                break;
            case FlyoutAction.Downloads:
                OpenDownloads();
                break;
            case FlyoutAction.OpenOccipLab:
                if ((_controller.WebUrl ?? _webUrl) is { Length: > 0 } address)
                {
                    SafeLaunch.OpenAddress(address);
                }

                break;
            case FlyoutAction.ShowLogs:
                Fire(ShowLogsAsync);
                break;
            case FlyoutAction.RunChecks:
                Fire(ShowChecksAsync);
                break;
            case FlyoutAction.Quit:
                Fire(ExitAsync);
                break;
        }
    }

    /// <summary>
    /// Exit: with a run going the person confirms first; the service is then asked to stop (its runs end as stopped by the user) and the tray leaves with it.
    /// A service that is already down just lets the tray leave.
    /// </summary>
    private async Task ExitAsync()
    {
        if (await RunMayBeGoingAsync())
        {
            var confirmed = ConfirmWindow.Ask(
                _theme, null, "Exit OccipLab Connector?",
                "A job is running on this computer. Exiting stops it and marks it as stopped by you; the web app offers to run it again. OccipLab Connector stays off until you open it again.",
                "Exit", danger: true, glyph: "cstop");
            if (!confirmed)
            {
                return;
            }
        }

        await _controller.ExitAsync(CancellationToken.None);
        Application.Current.Shutdown();
    }

    /// <summary>A fresh status decides whether Exit asks first; when it cannot be read the person is asked, as a run may be going.</summary>
    private async Task<bool> RunMayBeGoingAsync()
    {
        try
        {
            var status = await _controller.GetStatusAsync(CancellationToken.None);
            return status.CurrentRun is not null || status.Runs is { Count: > 0 };
        }
        catch (ServiceNotRunningException)
        {
            return false; // nothing is running here
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return true;
        }
    }

    /// <summary>The Start menu entry and <c>--open</c>: the application is being opened, so a stopped service is started first (one administrator prompt).</summary>
    public void OpenApplication() => Fire(async () =>
    {
        await StartServiceIfStoppedAsync();
        ShowMainWindow();
    });

    private async Task StartServiceIfStoppedAsync()
    {
        try
        {
            await _controller.EnsureServiceRunningAsync(s => SafeLaunch.RunElevatedAsync(s), Environment.SystemDirectory);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The window opens either way and says what the service is doing.
            TrayLog.Default.Write("The service could not be started on open", ex);
        }
    }

    private async Task PauseAsync(PauseChoice choice)
    {
        await (choice switch
        {
            PauseChoice.OneHour => _controller.PauseOneHourAsync(CancellationToken.None),
            PauseChoice.UntilTomorrow => _controller.PauseUntilTomorrowAsync(CancellationToken.None),
            _ => _controller.PauseUntilResumedAsync(CancellationToken.None),
        });
        await RefreshAsync();
    }

    private async Task StopRunAsync()
    {
        var confirmed = ConfirmWindow.Ask(
            _theme, null, "Stop this job?",
            "The run that is going now stops and is marked as stopped by you. The web app offers to run it again.",
            "Stop job", glyph: "cstop");
        if (confirmed)
        {
            await _controller.StopCurrentRunAsync(CancellationToken.None);
            await RefreshAsync();
        }
    }

    private async Task ShowLogsAsync()
    {
        try
        {
            SafeLaunch.OpenFolder(await _controller.GetLogsFolderAsync(CancellationToken.None));
        }
        catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
        {
            ConfirmWindow.Inform(_theme, null, TrayStatusViewModel.AppTitle, ex.Message);
        }
    }

    private async Task ShowChecksAsync()
    {
        try
        {
            var view = await RunChecksAsync();
            if (_checksWindow is { IsVisible: true } open)
            {
                open.Activate();
                return;
            }

            _checksWindow = new ChecksWindow(_theme, view, RunChecksAsync);
            _checksWindow.Closed += (_, _) => _checksWindow = null;
            _checksWindow.Show();
            _checksWindow.Activate();
        }
        catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
        {
            ConfirmWindow.Inform(_theme, null, TrayStatusViewModel.AppTitle, ex.Message);
        }
    }

    private async Task<ChecksViewModel> RunChecksAsync()
    {
        var checks = await _controller.RunChecksAsync(CancellationToken.None);
        var status = await _controller.GetStatusAsync(CancellationToken.None);
        return new ChecksViewModel(status.MachineName, status.ConnectorVersion, checks);
    }

    private void ShowPairing()
    {
        if (_pairingWindow is { IsVisible: true } open)
        {
            open.Activate();
            return;
        }

        try
        {
            _pairingWindow = new PairingWindow(_controller, _theme, _webUrl, runChecks: () => Fire(ShowChecksAsync));
            _pairingWindow.Closed += (_, _) =>
            {
                _pairingWindow = null;
                Fire(RefreshAsync);
            };
            _pairingWindow.Show();
            _pairingWindow.Activate();
        }
        catch (Exception ex)
        {
            // The dialog could not be built or shown: say so and log it, never end the tray.
            _pairingWindow = null;
            TrayLog.Default.Write("The pairing window could not open", ex);
            ConfirmWindow.Inform(_theme, null, TrayStatusViewModel.AppTitle, Program.ErrorMessage(TrayLog.Default));
        }
    }

    /// <summary>Runs an async handler from an event: an exception is shown to the person, never left to end the tray.</summary>
    private void Fire(Func<Task> work)
    {
        _ = Run();

        async Task Run()
        {
            try
            {
                await work();
            }
            catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
            {
                ConfirmWindow.Inform(_theme, null, TrayStatusViewModel.AppTitle, ex.Message);
            }
            catch (Exception ex)
            {
                TrayLog.Default.Write("A tray action failed", ex);
                ConfirmWindow.Inform(_theme, null, TrayStatusViewModel.AppTitle, Program.ErrorMessage(TrayLog.Default));
            }
        }
    }
}
