using System.ComponentModel;
using OccipLab.Connector.Presentation.Setup;

namespace OccipLab.Connector.Setup;

/// <summary>What the flow asks of the engine. The real one calls the Burn engine on a worker thread; the tests record the calls.</summary>
internal interface ISetupEngine
{
    /// <summary>Plan the action; the engine answers with a plan-complete event (<see cref="SetupFlow.Planned"/>).</summary>
    void Plan(SetupOperation operation);

    /// <summary>Apply the plan; the engine answers with an apply-complete event (<see cref="SetupFlow.AppliedAsync"/>).</summary>
    void Apply();

    /// <summary>Hand the install folder to the bundle (the variable that becomes the MSI property).</summary>
    void SetInstallFolder(string folder);

    /// <summary>End setup with this exit code.</summary>
    void Quit(int exitCode);
}

/// <summary>
/// The setup program's decisions, apart from the engine and the windows: which page each engine event and each button leads to, what runs when setup is
/// quiet or passive, how a files-in-use question is answered, what starts after a good install and what the finish checks do. Single-threaded: the host
/// calls every method on the window's thread. The only members read from the engine's threads are <see cref="CancelRequested"/>.
/// </summary>
internal sealed class SetupFlow
{
    private readonly SetupViewModel _view;
    private readonly SetupMode _mode;
    private readonly ISetupEngine _engine;
    private readonly FinishChecker _checker;
    private readonly IProcessStarter _starter;
    private readonly Func<string, bool> _fileExists;
    private readonly string _systemDirectory;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly Func<string?> _installedTrayCommand;
    private readonly Action<string> _log;
    private Action<bool>? _filesInUseAnswer;
    private volatile bool _cancelRequested;
    private bool _applying;
    private int _exitCode;
    private bool _quit;

    public SetupFlow(
        SetupViewModel view,
        SetupMode mode,
        ISetupEngine engine,
        FinishChecker checker,
        IProcessStarter starter,
        Func<string, bool> fileExists,
        string systemDirectory,
        IReadOnlyList<string>? allowedRoots = null,
        Func<string?>? installedTrayCommand = null,
        Action<string>? log = null)
    {
        _view = view;
        _mode = mode;
        _engine = engine;
        _checker = checker;
        _starter = starter;
        _fileExists = fileExists;
        _systemDirectory = systemDirectory;
        _allowedRoots = allowedRoots ?? InstallFolderRule.ProgramFilesRoots();
        _installedTrayCommand = installedTrayCommand ?? (() => null);
        _log = log ?? (_ => { });
    }

    public SetupViewModel View => _view;

    public SetupMode Mode => _mode;

    /// <summary>The window redraws from the view model when this is raised.</summary>
    public event Action? Changed;

    /// <summary>The window should close (setup has ended: the engine was told to quit).</summary>
    public event Action? CloseRequested;

    /// <summary>True from the moment the person cancelled; the engine thread answers its next event with a cancel.</summary>
    public bool CancelRequested => _cancelRequested;

    /// <summary>True while the engine is applying: closing the window then is a cancel, not a close.</summary>
    public bool IsApplying => _applying;

    /// <summary>True once setup has ended and the engine was told to quit.</summary>
    public bool IsClosed => _quit;

    /// <summary>The exit code setup ends with.</summary>
    public int ExitCode => _exitCode;

    /// <summary>Detect finished: the start state decides the first page; an unattended run goes straight on.</summary>
    public void Detected(SetupStart start)
    {
        // An update or a repair keeps the folder the connector is installed in (a first install offers the default or the person's choice).
        if (start.InstalledVersion is not null && InstalledFolder() is { } installed)
        {
            start = start with { DefaultFolder = installed };
        }

        _view.Start(start);

        if (start.IsNewerInstalled)
        {
            if (_mode.Unattended)
            {
                End(SetupOutcome.NewerVersionInstalled);
            }
            else
            {
                _exitCode = 0;
                Raise();
            }

            return;
        }

        if (_view.Page == SetupPage.Progress)
        {
            // /uninstall or /repair: no question to ask.
            Begin();
            return;
        }

        if (_mode.Unattended)
        {
            // /quiet and /passive install or update; on an installed version the engine finds nothing to do and ends well.
            if (_view.Page is SetupPage.Welcome or SetupPage.WelcomeUpdate)
            {
                _view.Install();
            }

            _view.Progress(new SetupProgress(0, SetupStep.Preparing));
            Begin();
            return;
        }

        Raise();
    }

    /// <summary>Detect failed (the engine reported an error, or the call threw): an unattended run ends with the error, a window shows the failed page.</summary>
    public void DetectFailed(SetupStart start, int hresult, string? logPath)
    {
        _view.Start(start);
        var result = SetupOutcome.Result(hresult, false, logPath);
        if (_mode.Unattended)
        {
            End(result.ErrorCode);
            return;
        }

        _view.Install();
        _view.Done(result);
        _exitCode = result.ErrorCode;
        Raise();
    }

    /// <summary>The filled button on the right.</summary>
    public void PrimaryClicked(string? folderText = null)
    {
        switch (_view.Page)
        {
            case SetupPage.Welcome:
            case SetupPage.WelcomeUpdate:
                _view.Install();
                Begin();
                break;
            case SetupPage.Options:
                ChooseFolder(folderText);
                break;
            case SetupPage.Maintenance:
                _view.Repair();
                Begin();
                break;
            case SetupPage.Failed:
                _view.Retry();
                Begin();
                break;
            case SetupPage.FilesInUse:
                _view.ContinueAfterFilesInUse();
                AnswerFilesInUse(true);
                break;
            case SetupPage.Finished:
                PairClicked();
                break;
            case SetupPage.Cancelled:
            case SetupPage.Removed:
            case SetupPage.NewerInstalled:
                Close();
                break;
            default:
                break;
        }

        Raise();
    }

    /// <summary>The outlined button before the primary one: Uninstall on the maintenance page.</summary>
    public void SecondaryClicked()
    {
        if (_view.Page == SetupPage.Maintenance)
        {
            _view.Uninstall();
            Begin();
        }

        Raise();
    }

    /// <summary>The link on the right: Options, or Open the log.</summary>
    public void LinkClicked()
    {
        switch (_view.Page)
        {
            case SetupPage.Welcome:
                _view.ShowOptions();
                break;
            case SetupPage.Failed:
                OpenLog();
                break;
            default:
                break;
        }

        Raise();
    }

    /// <summary>The button at the bottom left: Cancel, Back or Close.</summary>
    public void LeftClicked()
    {
        switch (_view.Page)
        {
            case SetupPage.Options:
                _view.Back();
                break;
            case SetupPage.Progress:
            case SetupPage.FilesInUse:
                CancelSetup();
                break;
            case SetupPage.Welcome:
            case SetupPage.WelcomeUpdate:
                End(SetupOutcome.UserExit);
                break;
            case SetupPage.Maintenance:
                _exitCode = 0;
                Close();
                break;
            case SetupPage.Failed:
                Close();
                break;
            default:
                break;
        }

        Raise();
    }

    /// <summary>The window's close button: while setup applies it is a cancel, otherwise setup ends.</summary>
    public void WindowClosing()
    {
        if (_quit)
        {
            return;
        }

        if (_applying || _view.Page is SetupPage.Progress or SetupPage.FilesInUse)
        {
            CancelSetup();
            Raise();
            return;
        }

        if (_view.Page is SetupPage.Welcome or SetupPage.WelcomeUpdate or SetupPage.Options)
        {
            _exitCode = SetupOutcome.UserExit;
        }

        Close();
    }

    /// <summary>The "Start it" fix of the finished page's service row: <c>sc.exe start</c> with the administrator prompt, then the checks again.</summary>
    public async Task StartServiceAsync(CancellationToken cancellationToken)
    {
        if (_view.Page != SetupPage.Finished)
        {
            return;
        }

        try
        {
            await _starter.RunAsync(SetupLaunches.StartService(_systemDirectory), cancellationToken).ConfigureAwait(true);
        }
        catch (Win32Exception)
        {
            // The prompt was refused or the program could not start: the row stays as it is.
        }

        await RunChecksAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>The engine finished planning.</summary>
    public void Planned(bool succeeded, int hresult)
    {
        if (_cancelRequested)
        {
            AppliedCore(unchecked((int)0x80070642), false, null);
            return;
        }

        if (!succeeded)
        {
            AppliedCore(hresult, false, null);
            return;
        }

        _applying = true;
        _engine.Apply();
    }

    /// <summary>One progress event: how far overall, and which step the engine and the MSI are in.</summary>
    public void ApplyProgress(int overallPercent, SetupStep step)
    {
        _view.Progress(new SetupProgress(overallPercent, step));
        Raise();
    }

    /// <summary>
    /// The engine found OccipLab Connector's files in use (the tray runs during an update). Unattended runs answer with "close and continue" at once; with a
    /// window the files-in-use page asks, and the answer goes back when the person presses Continue (true) or Cancel (false).
    /// </summary>
    public void FilesInUse(Action<bool> answer)
    {
        if (_mode.Unattended)
        {
            answer(true);
            return;
        }

        _filesInUseAnswer = answer;
        _view.FilesInUse();
        if (_view.Page != SetupPage.FilesInUse)
        {
            // Not on the progress page (nothing to ask on): close and continue.
            AnswerFilesInUse(true);
        }

        Raise();
    }

    /// <summary>
    /// <see cref="AppliedAsync"/> for the engine's thread to start: an exception in it is logged and ends setup with an error instead of being lost, so a run
    /// never waits for a result that cannot come.
    /// </summary>
    public async Task AppliedSafeAsync(int hresult, bool restartRequired, string? logPath)
    {
        try
        {
            await AppliedAsync(hresult, restartRequired, logPath).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log($"Showing the result failed: {ex}");
            End(SetupOutcome.InstallFailure);
        }
    }

    /// <summary>The engine finished applying (or planning failed). Ends an unattended run; otherwise shows the final page and runs the finish checks.</summary>
    public async Task AppliedAsync(int hresult, bool restartRequired, string? logPath)
    {
        _applying = false;
        var result = SetupOutcome.Result(hresult, _cancelRequested, logPath);
        _exitCode = SetupOutcome.ExitCode(result, restartRequired);

        if (_mode.Unattended)
        {
            // A quiet or passive run has no finish page: it ends with the engine's code (and starts nothing).
            End(_exitCode);
            return;
        }

        _view.Done(result);
        Raise();

        if (_view.Page != SetupPage.Finished)
        {
            return;
        }

        if (_view.Operation is SetupOperation.Install or SetupOperation.Update)
        {
            StartTray(pair: false);
        }

        await RunChecksAsync(CancellationToken.None).ConfigureAwait(true);
    }

    private void AppliedCore(int hresult, bool restart, string? logPath)
    {
        _ = AppliedSafeAsync(hresult, restart, logPath);
    }

    private void Begin()
    {
        var operation = _view.Operation ?? SetupOperation.Install;
        _cancelRequested = false;
        if (operation is not SetupOperation.Uninstall)
        {
            var folder = InstallFolderRule.Normalize(_view.Folder, _allowedRoots);
            if (folder is null)
            {
                // The default folder is always acceptable; a folder that got here some other way is not passed on.
                AppliedCore(unchecked((int)0x80070057), false, null);
                return;
            }

            _engine.SetInstallFolder(folder);
        }

        _engine.Plan(operation);
    }

    private string? InstalledFolder()
    {
        try
        {
            return InstallFolderRule.FromTrayCommand(_installedTrayCommand(), _allowedRoots);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void ChooseFolder(string? text)
    {
        var folder = InstallFolderRule.Normalize(text, _allowedRoots);
        if (folder is null)
        {
            _view.ShowFolderProblem();
            return;
        }

        _view.SetFolder(folder);
    }

    private void CancelSetup()
    {
        _cancelRequested = true;
        _view.Cancel();
        AnswerFilesInUse(false);
    }

    private void AnswerFilesInUse(bool closeAndContinue)
    {
        var answer = _filesInUseAnswer;
        _filesInUseAnswer = null;
        answer?.Invoke(closeAndContinue);
    }

    private void PairClicked()
    {
        StartTray(pair: true);
        Close();
    }

    private void StartTray(bool pair)
    {
        var folder = InstallFolderRule.Normalize(_view.Folder, _allowedRoots);
        if (folder is null)
        {
            return;
        }

        var spec = SetupLaunches.Tray(folder, pair);
        if (!_fileExists(spec.FileName))
        {
            return;
        }

        try
        {
            _starter.Start(spec);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // The tray not starting never blocks setup: it starts at the next sign-in.
        }
    }

    private void OpenLog()
    {
        var spec = SetupLaunches.OpenLog(_view.LogPath, _fileExists);
        if (spec is null)
        {
            return;
        }

        try
        {
            _starter.Start(spec);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // No program shows log files: nothing to do.
        }
    }

    private async Task RunChecksAsync(CancellationToken cancellationToken)
    {
        var checks = await _checker.RunAsync(cancellationToken).ConfigureAwait(true);
        _view.Checks(checks);
        Raise();
    }

    private void End(int exitCode)
    {
        _exitCode = exitCode;
        Close();
    }

    private void Close()
    {
        if (_quit)
        {
            return;
        }

        _quit = true;
        _engine.Quit(_exitCode);
        CloseRequested?.Invoke();
    }

    private void Raise() => Changed?.Invoke();
}
