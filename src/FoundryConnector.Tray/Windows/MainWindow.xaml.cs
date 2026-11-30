using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using FoundryConnector.Ipc;
using FoundryConnector.Presentation;
using FoundryConnector.Tray.Controls;
using FoundryConnector.Tray.Flyout;
using FoundryConnector.Tray.Theming;

namespace FoundryConnector.Tray.Windows;

/// <summary>What the main window asks of the tray program around it: pairing, the checks, the logs, and (replaceable for a check by hand) the two elevated starts.</summary>
public sealed record MainWindowHost(Action Pair, Action RunChecks, Action ShowLogs, Func<ElevatedStart, Task<ElevatedResult>>? RunElevated = null);

/// <summary>
/// The connector's main window (04 section 2a, design 25; <c>main-window-*.png</c>). It draws a <see cref="MainWindowViewModel"/> and asks the service for
/// everything through <see cref="MainWindowPresenter"/>: the Resources, Jobs and Runtimes cards, the pairing hero, the downloads popup and the menus. It
/// asks for the status every second while it is visible and not minimised, and updates rows in place (stable row views by GPU uuid, attempt id and role), so a
/// switch or a button never moves under the pointer. Closing it hides the window and keeps the tray.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>How often the window asks the service for its status while it is on the screen.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan ProblemLifetime = TimeSpan.FromSeconds(12);

    private readonly MainWindowPresenter _presenter;
    private readonly MainWindowHost _host;
    private readonly DispatcherTimer _timer = new() { Interval = RefreshInterval };
    private readonly DispatcherTimer _problemTimer = new() { Interval = ProblemLifetime };
    private readonly Dictionary<string, GpuRowView> _gpuViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JobRowView> _jobViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RuntimeRowView> _runtimeViews = new(StringComparer.Ordinal);
    private readonly DownloadsPopup _downloads = new();
    private readonly MenuPopup _more = new(310, "More");
    private readonly MenuPopup _pauseMenu = new(190, "Pause new work: how long");
    private readonly List<ToggleButton> _themeSegments = [];
    private Button? _openFoundryItem;
    private Button? _detachItem;
    private MainWindowViewModel? _view;
    private string? _problem;
    private bool _refreshing;
    private bool _closing;
    private bool _firstViewShown;
    private bool _busy;
    private string? _pillKey;
    private string? _bandsKey;

    public MainWindow(ThemeService theme, MainWindowPresenter presenter, MainWindowHost host)
    {
        InitializeComponent();
        Theme = theme;
        _presenter = presenter;
        _host = host;
        theme.Attach(this);

        BuildSkeleton();
        BuildMenus();
        WireEvents();

        _timer.Tick += async (_, _) => await RefreshIfVisibleAsync();
        _problemTimer.Tick += (_, _) => ClearProblem();
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible)
            {
                _timer.Start();
                await RefreshAsync();
            }
            else
            {
                _timer.Stop();
                CloseOverlays();
            }
        };
        StateChanged += async (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
            {
                await RefreshIfVisibleAsync();
            }
        };
    }

    /// <summary>The theme service the window is attached to, for the dialogs it opens.</summary>
    public ThemeService Theme { get; }

    /// <summary>The root of the window's content.</summary>
    public Grid Body => ContentRoot;

    /// <summary>The view now drawn, for tests and for the harness.</summary>
    public MainWindowViewModel? View => _view;

    /// <summary>Whether the downloads popup is open.</summary>
    public bool IsDownloadsOpen => _downloads.IsOpen;

    /// <summary>The downloads button (the popup is anchored under it).</summary>
    public Button DownloadsToggle => DownloadsButton;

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

    /// <summary>Opens the downloads popup under the Downloads button (the tray flyout's "Downloads").</summary>
    public async Task ShowDownloadsAsync()
    {
        ShowOrActivate();
        await RefreshAsync();
        if (DownloadsButton.IsVisible && DownloadsButton.IsEnabled && !_downloads.IsOpen)
        {
            OpenDownloads();
        }
    }

    /// <summary>Really closes the window (the tray is quitting); an ordinary close only hides it.</summary>
    public void CloseForExit()
    {
        _closing = true;
        _timer.Stop();
        _problemTimer.Stop();
        Close();
    }

    /// <summary>Asks the service for its status now and draws it. Calls do not overlap: one that finds another running does nothing.</summary>
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var view = await _presenter.RefreshAsync(CancellationToken.None);
            Apply(view);
        }
        catch (Exception ex) when (ex is PipeCallFailedException or IOException or TimeoutException)
        {
            // The pipe failed in a way the presenter did not name: keep what is drawn; the next tick tries again.
        }
        finally
        {
            _refreshing = false;
        }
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

    private async Task RefreshIfVisibleAsync()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            await RefreshAsync();
        }
    }

    // ----- drawing -----

    private void Apply(MainWindowViewModel view)
    {
        _view = view;
        var hero = view.Mode == MainWindowMode.NotPaired;
        var down = view.Mode == MainWindowMode.ServiceNotRunning;

        MachineText.Text = view.Header.MachineName;
        PillText.Text = view.Header.StateWord;
        StatePill.Style = (Style)FindResource(PillStyle(view.Header.IconKey));
        PillIcon.Kind = PillGlyph(view.Header.IconKey);
        if (view.Header.IconKey != _pillKey)
        {
            // The spinner starts once, on entering Preparing: restarting it every tick would make it jump.
            _pillKey = view.Header.IconKey;
            if (_pillKey == "preparing")
            {
                Ui.Spin(PillIcon);
            }
            else
            {
                PillIcon.RenderTransform = Transform.Identity;
            }
        }

        AutomationProperties.SetName(StatePill, $"State: {view.Header.StateWord}");
        AccountText.Text = view.Header.Account;
        StatePill.Visibility = Visibility.Visible;
        AccountText.Visibility = Visibility.Visible;
        PillSkeleton.Visibility = AccountSkeleton.Visibility = Visibility.Collapsed;
        Title = $"{view.Header.MachineName} - Foundry Connector";

        DownloadsButton.Visibility = hero ? Visibility.Collapsed : Visibility.Visible;
        DownloadsButton.IsEnabled = view.DownloadsEnabled;
        Badge.Visibility = view.DownloadsBadge > 0 ? Visibility.Visible : Visibility.Collapsed;
        BadgeText.Text = view.DownloadsBadge.ToString(System.Globalization.CultureInfo.InvariantCulture);
        AutomationProperties.SetName(DownloadsButton, view.DownloadsBadge > 0 ? $"Downloads, {view.DownloadsBadge} active" : "Downloads");

        ResumeButton.Visibility = !hero && view.CanResume ? Visibility.Visible : Visibility.Collapsed;
        PauseHost.Visibility = !hero && !view.CanResume ? Visibility.Visible : Visibility.Collapsed;
        PauseHost.IsEnabled = view.CanPause;
        PauseHost.Opacity = view.CanPause ? 1 : 0.45;

        RenderBands();

        if (!_firstViewShown)
        {
            _firstViewShown = true;
            Skeleton.Visibility = Visibility.Collapsed;
            Skeleton.Children.Clear();
        }

        Hero.Visibility = hero ? Visibility.Visible : Visibility.Collapsed;
        CardsScroll.Visibility = hero ? Visibility.Collapsed : Visibility.Visible;
        HeroGpu.Visibility = view.HeroGpuLine is null ? Visibility.Collapsed : Visibility.Visible;
        HeroGpuText.Text = view.HeroGpuLine ?? string.Empty;

        if (!hero && !down)
        {
            ApplyCards(view);
        }
        else if (down)
        {
            // The service is down: the cards keep the last answer, greyed and out of reach, as the mock draws them.
            CardsPanel.Opacity = 0.5;
            CardsPanel.IsHitTestVisible = false;
            CloseOverlays();
            return;
        }

        CardsPanel.Opacity = 1;
        CardsPanel.IsHitTestVisible = true;
        if (_downloads.IsOpen && _presenter.LastStatus is { } status)
        {
            _downloads.Update(new DownloadsViewModel(status, _presenter.Downloads.Finished));
        }
    }

    private void ApplyCards(MainWindowViewModel view)
    {
        GpuHint.Text = view.Gpus.Count switch { 0 => "No GPU found", 1 => "1 GPU found", var n => $"{n} GPUs found" };
        var gpuKeys = view.Gpus.Select((g, i) => g.Uuid ?? $"{g.Name}#{i}").ToList();
        Reconcile(GpuRows, _gpuViews, view.Gpus, gpuKeys, () =>
        {
            var row = new GpuRowView();
            row.SwitchRequested += OnGpuSwitch;
            return row;
        }, (v, d) => v.Update(d));
        AllOffLine.Visibility = view.AllGpusOff ? Visibility.Visible : Visibility.Collapsed;
        AllOffText.Text = view.AllGpusOffText;

        Reconcile(JobRows, _jobViews, view.Jobs, view.Jobs.Select(j => j.AttemptId).ToList(), () =>
        {
            var row = new JobRowView();
            row.StopRequested += OnStopJob;
            return row;
        }, (v, d) => v.Update(d));
        JobsEmpty.Visibility = view.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        JobsEmptyText.Text = view.JobsEmptyText;

        Reconcile(RuntimeRows, _runtimeViews, view.Runtimes, view.Runtimes.Select(r => r.Role).ToList(), () =>
        {
            var row = new RuntimeRowView();
            row.DownloadRequested += OnDownloadRole;
            return row;
        }, (v, d) => v.Update(d));
    }

    private static void Reconcile<TData, TView>(
        Panel panel, Dictionary<string, TView> views, IReadOnlyList<TData> items, List<string> keys, Func<TView> create, Action<TView, TData> update)
        where TView : UIElement
    {
        var keep = keys.ToHashSet(StringComparer.Ordinal);
        foreach (var gone in views.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            panel.Children.Remove(views[gone]);
            views.Remove(gone);
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (!views.TryGetValue(keys[i], out var view))
            {
                view = create();
                views[keys[i]] = view;
            }

            if (panel.Children.Count <= i || !ReferenceEquals(panel.Children[i], view))
            {
                panel.Children.Remove(view);
                panel.Children.Insert(Math.Min(i, panel.Children.Count), view);
            }

            update(view, items[i]);
        }
    }

    private static string PillStyle(string iconKey) => iconKey switch
    {
        "idle" => "PillSuccess",
        "busy" or "preparing" => "PillBusy",
        "attention" => "PillWarning",
        "down" => "PillDanger",
        _ => "PillMuted",
    };

    private static string PillGlyph(string iconKey) => iconKey switch
    {
        "idle" => "ccheck",
        "busy" => "activity",
        "preparing" => "loader",
        "paused" => "cpause",
        "attention" => "talert",
        "down" => "calert",
        _ => "unplug",
    };

    // ----- the notice band and the inline message -----

    /// <summary>The problem line now shown, or null (for tests).</summary>
    public string? Problem => _problem;

    /// <summary>The buttons of the notice band and the inline message now drawn, for tests.</summary>
    public IReadOnlyList<Button> BandButtons => Bands.Children.OfType<Border>().SelectMany(b => FindButtons(b)).ToList();

    private static IEnumerable<Button> FindButtons(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button)
            {
                yield return button;
            }

            foreach (var inner in FindButtons(child))
            {
                yield return inner;
            }
        }
    }

    private void RenderBands()
    {
        if (_view is null)
        {
            Bands.Children.Clear();
            _bandsKey = null;
            return;
        }

        // Redrawn only when what it says changes: a band rebuilt every second would take a button from under the pointer and the keyboard focus.
        var notice = _presenter.VisibleNotice(_view);
        var key = $"{notice?.Kind}|{notice?.Text}|{notice?.PrimaryAction}|{_problem}";
        if (key == _bandsKey)
        {
            return;
        }

        _bandsKey = key;
        Bands.Children.Clear();
        if (notice is not null)
        {
            Bands.Children.Add(BuildNotice(notice));
        }

        if (_problem is not null)
        {
            Bands.Children.Add(BuildProblem(_problem));
        }
    }

    private Border BuildNotice(NoticeView notice)
    {
        var (style, glyph, brush) = notice.Kind switch
        {
            NoticeKind.Error => ("NoticeBandDanger", "calert", "Danger"),
            NoticeKind.Warning => ("NoticeBandWarning", "talert", "Warning"),
            _ when notice.PrimaryAction == "download-runtimes" => ("NoticeBandInfo", "download", "AccentText"),
            _ => ("NoticeBandMuted", "cpause", "TextMuted"),
        };

        var grid = Ui.Columns(Ui.Auto, Ui.Star, Ui.Auto);
        Ui.In(grid, Ui.Icon(glyph, 20, brush), 0);
        var message = Ui.Text(notice.Text, 13, wrap: true);
        message.Margin = new Thickness(10, 0, 10, 0);
        Ui.In(grid, message, 1);

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        switch (notice.PrimaryAction)
        {
            case "download-runtimes":
                actions.Children.Add(NoticeButton("Download now", primary: true, glyph: null, async () => await Act(() => _presenter.DownloadAllAsync(CancellationToken.None))));
                actions.Children.Add(NoticeButton("Later", primary: false, glyph: null, () =>
                {
                    _presenter.DismissDownloadNotice();
                    RenderBands();
                }));
                break;
            case "start-service":
                actions.Children.Add(NoticeButton("Start it", primary: true, glyph: "shield", async () => await StartServiceAsync()));
                break;
            default:
                if (notice.Kind == NoticeKind.Warning)
                {
                    actions.Children.Add(NoticeButton("Run checks", primary: false, glyph: null, _host.RunChecks));
                }

                break;
        }

        Ui.In(grid, actions, 2);

        var band = new Border { Style = (Style)FindResource(style), Margin = new Thickness(0, 0, 0, 12), Child = grid };
        AutomationProperties.SetName(band, notice.Text);
        return band;
    }

    private Border BuildProblem(string text)
    {
        var grid = Ui.Columns(Ui.Auto, Ui.Star, Ui.Auto);
        Ui.In(grid, Ui.Icon("calert", 16, "Danger"), 0);
        var message = Ui.Text(text, 13, wrap: true);
        message.Margin = new Thickness(10, 0, 10, 0);
        Ui.In(grid, message, 1);
        var close = Ui.IconButton("x", "Dismiss this message");
        close.Width = close.Height = 24;
        close.Click += (_, _) => ClearProblem();
        Ui.In(grid, close, 2);

        var band = new Border { Style = (Style)FindResource("NoticeBandDanger"), Margin = new Thickness(0, 0, 0, 12), Child = grid };
        AutomationProperties.SetName(band, text);
        return band;
    }

    private Button NoticeButton(string text, bool primary, string? glyph, Action click)
    {
        var button = new Button { Height = 30, Style = (Style)FindResource(primary ? "PrimaryButton" : "SecondaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        Ui.SetButtonContent(button, text, glyph);
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private void ShowProblem(string text)
    {
        _problem = text;
        _problemTimer.Stop();
        _problemTimer.Start();
        RenderBands();
    }

    private void ClearProblem()
    {
        _problemTimer.Stop();
        if (_problem is null)
        {
            return;
        }

        _problem = null;
        RenderBands();
    }

    // ----- actions -----

    private async Task Act(Func<Task<string?>> action)
    {
        ClearProblem();
        var problem = await action();
        if (problem is not null)
        {
            ShowProblem(problem);
        }

        await RefreshAsync();
    }

    private async void OnGpuSwitch(GpuRowView view, bool wanted)
    {
        if (view.Row is not { Uuid: { } uuid } row)
        {
            return;
        }

        // Turning off a GPU a job holds asks first: the job keeps running, only new jobs stop coming.
        if (!wanted && row.InUseKind is { } kind
            && !ConfirmWindow.Ask(Theme, this, ConfirmTexts.TurnOffGpuInUse(kind, row.InUseJobName)))
        {
            return;
        }

        await Act(() => _presenter.SetGpuAsync(uuid, wanted, CancellationToken.None));
    }

    private async void OnStopJob(JobRowView view, bool force)
    {
        if (view.Row is not { } row)
        {
            return;
        }

        var text = force ? ConfirmTexts.ForceStop() : ConfirmTexts.StopJob(row.KindWord, row.Name == row.AttemptId ? null : row.Name);
        if (!ConfirmWindow.Ask(Theme, this, text))
        {
            return;
        }

        await Act(() => _presenter.StopJobAsync(row.AttemptId, force, CancellationToken.None));
    }

    private async void OnDownloadRole(RuntimeRowView view)
    {
        if (view.Row is { } row)
        {
            await Act(() => _presenter.DownloadAsync(row.Role, CancellationToken.None));
        }
    }

    private async void OnDownloadAction(DownloadRow row, DownloadAction action)
    {
        await Act(() => action switch
        {
            DownloadAction.Pause => _presenter.PauseDownloadAsync(row.Role, CancellationToken.None),
            DownloadAction.Resume => _presenter.ResumeDownloadAsync(row.Role, CancellationToken.None),
            DownloadAction.Retry => _presenter.DownloadAsync(row.Role, CancellationToken.None),
            _ => _presenter.StopDownloadAsync(row.Role, CancellationToken.None),
        });
    }

    /// <summary>"Start it": asks Windows for an administrator and starts the service. Public so the flow can be tested through the host's seam.</summary>
    public async Task StartServiceAsync()
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            ClearProblem();
            var result = await RunElevated(SafeLaunch.StartServiceStart(Environment.SystemDirectory));
            if (MainWindowPresenter.Describe(result, "Starting the service") is { } problem)
            {
                ShowProblem(problem);
                return;
            }

            // The service needs a moment to open its pipe; the next ticks pick it up, and one is asked for now.
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowProblem(MainWindowPresenter.Describe(new ElevatedResult(ElevatedOutcome.Failed, -1), "Starting the service")!);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task DetachAsync()
    {
        if (!_busy && ConfirmWindow.Ask(Theme, this, ConfirmTexts.Detach()))
        {
            await RunDetachAsync();
        }
    }

    /// <summary>Detach after the person confirmed: the administrator prompt, then the window shows what the service now says.</summary>
    public async Task RunDetachAsync()
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            ClearProblem();
            var result = await RunElevated(SafeLaunch.DetachStart(AppContext.BaseDirectory));
            if (MainWindowPresenter.Describe(result, "Detaching") is { } problem)
            {
                ShowProblem(problem);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowProblem(MainWindowPresenter.Describe(new ElevatedResult(ElevatedOutcome.Failed, -1), "Detaching")!);
        }
        finally
        {
            SetBusy(false);
        }

        await RefreshAsync();
    }

    private Task<ElevatedResult> RunElevated(ElevatedStart start) =>
        (_host.RunElevated ?? (s => SafeLaunch.RunElevatedAsync(s)))(start);

    /// <summary>While an administrator prompt is pending the notice buttons and Detach are off, so it cannot be started twice.</summary>
    private void SetBusy(bool busy)
    {
        _busy = busy;
        Bands.IsEnabled = !busy;
        if (_detachItem is not null)
        {
            _detachItem.IsEnabled = !busy && _presenter.LastStatus is { Paired: true };
        }
    }

    // ----- menus, popups, events -----

    private void WireEvents()
    {
        DownloadsButton.Click += (_, _) => ToggleDownloads();
        PauseButton.Click += async (_, _) => await Act(() => _presenter.PauseAsync(PauseChoice.UntilResumed, CancellationToken.None));
        PauseChevron.Click += (_, _) => TogglePause();
        ResumeButton.Click += async (_, _) => await Act(() => _presenter.ResumeAsync(CancellationToken.None));
        MoreButton.Click += (_, _) => ToggleMore();
        PairButton.Click += (_, _) => _host.Pair();
        HeroChecksButton.Click += (_, _) => _host.RunChecks();

        _downloads.ActionRequested += OnDownloadAction;
        _downloads.ClearFinishedRequested += () =>
        {
            _presenter.Downloads.Clear();
            if (_presenter.LastStatus is { } status)
            {
                _downloads.Update(new DownloadsViewModel(status, _presenter.Downloads.Finished));
            }
        };
        _downloads.Opened += () =>
        {
            Scrim.Visibility = Visibility.Visible;
            SetPressed(DownloadsButton, true);
        };
        _downloads.Closed += () =>
        {
            Scrim.Visibility = Visibility.Collapsed;
            SetPressed(DownloadsButton, false);
        };
        _more.Closed += () => SetPressed(MoreButton, false);
    }

    private void BuildMenus()
    {
        _openFoundryItem = _more.AddItem("ext", "Open Foundry", () => SafeLaunch.OpenAddress(_presenter.WebUrl));
        _more.AddItem("check", "Run checks", _host.RunChecks);
        _more.AddItem("file", "Show logs", _host.ShowLogs);
        _more.AddSeparator();
        _more.AddRow(BuildThemeRow());
        _more.AddSeparator();
        _detachItem = _more.AddItem("unplug", "Detach this computer...", async () => await DetachAsync(), danger: true);

        _pauseMenu.AddItem("cpause", "Until I resume", async () => await Act(() => _presenter.PauseAsync(PauseChoice.UntilResumed, CancellationToken.None)));
        _pauseMenu.AddItem("clock", "For 1 hour", async () => await Act(() => _presenter.PauseAsync(PauseChoice.OneHour, CancellationToken.None)));
        _pauseMenu.AddItem("clock", "Until tomorrow", async () => await Act(() => _presenter.PauseAsync(PauseChoice.UntilTomorrow, CancellationToken.None)));
    }

    private Grid BuildThemeRow()
    {
        var grid = Ui.Columns(Ui.Px(16), Ui.Star, Ui.Auto);
        grid.Margin = new Thickness(14, 4, 14, 4);
        grid.Height = 34;
        Ui.In(grid, Ui.Icon("palette"), 0);
        var label = Ui.Text("Theme", 13);
        label.Margin = new Thickness(10, 0, 0, 0);
        Ui.In(grid, label, 1);

        var segmented = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
        segmented.SetResourceReference(Border.BackgroundProperty, "Sunken");
        segmented.SetResourceReference(Border.BorderBrushProperty, "Border");
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (preference, text) in new[] { (ThemePreference.System, "System"), (ThemePreference.Light, "Light"), (ThemePreference.Dark, "Dark") })
        {
            var segment = new ToggleButton { Content = text, Style = (Style)FindResource("SegmentButton"), Tag = preference, Margin = new Thickness(preference == ThemePreference.System ? 0 : 2, 0, 0, 0) };
            AutomationProperties.SetName(segment, $"Theme: {text}");
            segment.Click += (_, _) =>
            {
                Theme.SetPreference(preference);
                SyncThemeSegments();
            };
            _themeSegments.Add(segment);
            panel.Children.Add(segment);
        }

        segmented.Child = panel;
        Ui.In(grid, segmented, 2);
        SyncThemeSegments();
        return grid;
    }

    private void SyncThemeSegments()
    {
        foreach (var segment in _themeSegments)
        {
            segment.IsChecked = (ThemePreference)segment.Tag == Theme.Preference;
        }
    }

    private void ToggleMore()
    {
        if (_more.IsOpen || _more.JustClosed)
        {
            _more.Close();
            return;
        }

        SyncThemeSegments();
        _openFoundryItem!.IsEnabled = SafeLaunch.IsHttpsAddress(_presenter.WebUrl);
        _detachItem!.IsEnabled = !_busy && _presenter.LastStatus is { Paired: true };
        SetPressed(MoreButton, true);
        _more.Open(MoreButton, alignRight: true);
    }

    private void TogglePause()
    {
        if (_pauseMenu.IsOpen || _pauseMenu.JustClosed)
        {
            _pauseMenu.Close();
            return;
        }

        _pauseMenu.Open(PauseChevron, alignRight: true);
    }

    private void ToggleDownloads()
    {
        if (_downloads.IsOpen || _downloads.JustClosed)
        {
            _downloads.Close();
            return;
        }

        OpenDownloads();
    }

    private void OpenDownloads()
    {
        var status = _presenter.LastStatus;
        _downloads.Update(status is null
            ? new DownloadsViewModel(new StatusDto(ConnectorState.Idle, string.Empty, null, false, false, null, [], null, null, null, string.Empty))
            : new DownloadsViewModel(status, _presenter.Downloads.Finished));
        _downloads.Open(DownloadsButton, ContentRoot);
    }

    private void CloseOverlays()
    {
        _downloads.Close();
        _more.Close();
        _pauseMenu.Close();
    }

    /// <summary>The pressed look of a button whose popup is open: the accent colours of the mocks' <c>.btn.pressed</c>.</summary>
    private static void SetPressed(Button button, bool pressed)
    {
        if (pressed)
        {
            button.SetResourceReference(BackgroundProperty, "AccentSoft");
            button.SetResourceReference(BorderBrushProperty, "Accent");
            button.SetResourceReference(ForegroundProperty, "AccentText");
        }
        else
        {
            button.ClearValue(BackgroundProperty);
            button.ClearValue(BorderBrushProperty);
            button.ClearValue(ForegroundProperty);
        }
    }

    // ----- the skeleton before the first answer -----

    private void BuildSkeleton()
    {
        foreach (var (title, glyph, rows) in new[] { ("Resources", "cpu", 2), ("Jobs on this computer", "activity", 1), ("Runtimes", "download", 2) })
        {
            var stack = new StackPanel();
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 9, 16, 9) };
            header.Children.Add(Ui.Icon(glyph, 16, "TextMuted"));
            var heading = Ui.Text(title, 14, semibold: true);
            heading.Margin = new Thickness(8, 0, 0, 0);
            header.Children.Add(heading);
            stack.Children.Add(header);
            for (var i = 0; i < rows; i++)
            {
                stack.Children.Add(SkeletonRow());
            }

            Skeleton.Children.Add(new Border
            {
                Style = (Style)FindResource("Card"),
                Margin = new Thickness(0, Skeleton.Children.Count == 0 ? 0 : 12, 0, 0),
                Child = stack,
            });
        }
    }

    private static Border SkeletonRow()
    {
        var grid = Ui.Columns(Ui.Auto, Ui.Star, Ui.Auto);
        Ui.In(grid, SkeletonBlock(32, 32, 8), 0);
        var text = new StackPanel { Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(SkeletonBlock(220, 14, 4));
        var second = SkeletonBlock(320, 11, 4);
        second.Margin = new Thickness(0, 7, 0, 0);
        text.Children.Add(second);
        Ui.In(grid, text, 1);
        Ui.In(grid, SkeletonBlock(120, 14, 4), 2);
        return Ui.RowFrame(grid);
    }

    private static Border SkeletonBlock(double width, double height, double radius)
    {
        var block = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(radius), HorizontalAlignment = HorizontalAlignment.Left };
        block.SetResourceReference(Border.BackgroundProperty, "Sunken");
        if (SystemParameters.ClientAreaAnimation)
        {
            block.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.45, 1, TimeSpan.FromSeconds(0.7))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            });
        }

        return block;
    }
}
