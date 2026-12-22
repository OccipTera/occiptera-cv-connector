using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using OccipLab.Connector.Presentation.Setup;
using WixToolset.BootstrapperApplicationApi;

namespace OccipLab.Connector.Setup;

/// <summary>The one window call setup needs: a parent for the engine's apply when the run has no window of its own.</summary>
internal static partial class NativeWindows
{
    /// <summary>The desktop window, which always exists in the user's session (zero only if the call fails).</summary>
    internal static IntPtr DesktopWindow() => GetDesktopWindow();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDesktopWindow();
}

/// <summary>
/// The thin glue between the Burn engine and <see cref="SetupFlow"/>: each engine event is turned into the flow's own inputs and handed to the window's
/// thread, and the flow's decisions are turned back into engine calls. Everything that decides something is in <c>Logic/</c> and tested; this file only wires.
/// </summary>
internal sealed class SetupApplication : BootstrapperApplication, ISetupEngine
{
    private const string MsiPackageId = "OccipLabConnectorMsi";
    private const string InstallFolderVariable = "InstallFolder";
    private const string LogVariable = "WixBundleLog";

    private IEngine? _engine;
    private SetupMode _mode = new(SetupDisplay.Full, SetupRequest.Install);
    private DetectionTracker _detection = new("0.0.0");
    private StepTracker _steps = new(SetupOperation.Install);
    private SetupFlow? _flow;
    private EngineCalls? _calls;
    private Dispatcher? _dispatcher;
    private SetupWindow? _window;
    private IntPtr _windowHandle;
    private int _exitCode;

    protected override void OnCreate(CreateEventArgs args)
    {
        base.OnCreate(args);
        _engine = args.Engine;
        _mode = new SetupMode(WixMapping.Display(args.Command.Display), WixMapping.Request(args.Command.Action));
        _detection = new DetectionTracker(ThisVersion());
        if (args.Command.Relation == RelationType.Upgrade)
        {
            _detection.RemovedByUpgrade();
        }
    }

    protected override void Run()
    {
        var engine = _engine ?? throw new InvalidOperationException("The engine is not ready.");
        engine.Log(LogLevel.Standard, $"OccipLab Connector setup {_detection.ThisVersion}: display {_mode.Display}, request {_mode.Request}.");

        // The engine's hand-over runs on a thread that is already in the multithreaded apartment; WPF needs its own single-threaded one.
        var ui = new Thread(() =>
        {
            try
            {
                RunWindow(engine);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                engine.Log(LogLevel.Standard, $"The setup window failed: {ex}");
                _exitCode = SetupOutcome.InstallFailure;
            }
        })
        {
            Name = "OccipLab Connector setup window",
        };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();

        engine.Quit(_exitCode);
    }

    private void RunWindow(IEngine engine)
    {
        if (_mode.Request == SetupRequest.Unsupported)
        {
            // /layout and the other actions this setup does not offer: nothing is detected or changed, and nothing waits for an answer.
            engine.Log(LogLevel.Standard, "This setup does not offer that command-line action; it ended without changing anything.");
            _exitCode = SetupOutcome.InvalidCommandLine;
            return;
        }

        if (_mode.Request == SetupRequest.Help)
        {
            // /?: nothing is detected or changed. Quiet help has nothing to show.
            if (_mode.ShowsWindow)
            {
                MessageBox.Show(SetupUsage.Text, SetupUsage.Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }

            return;
        }

        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        _dispatcher = application.Dispatcher;
        SetupTheme.Apply(application);

        var view = new SetupViewModel();
        var runKey = new RegistryRunKeyReader();
        var flow = new SetupFlow(
            view, _mode, this, new FinishChecker(new PipeStatusSource(), runKey), new ShellProcessStarter(), File.Exists, Environment.SystemDirectory,
            installedTrayCommand: () => runKey.Read(FinishChecker.RunValueName),
            log: message => engine.Log(LogLevel.Standard, message));
        _flow = flow;
        _calls = new EngineCalls(
            new EngineApi(engine),
            message => engine.Log(LogLevel.Standard, message),
            hresult => OnWindowThread(() => flow.DetectFailed(_detection.Build(_mode, DefaultFolder()), hresult, LogPath())),
            hresult => OnWindowThread(() => flow.Planned(false, hresult)),
            hresult => OnWindowThread(() => _ = flow.AppliedSafeAsync(hresult, false, LogPath())),
            NativeWindows.DesktopWindow);
        flow.CloseRequested += application.Shutdown;

        if (_mode.ShowsWindow)
        {
            _window = new SetupWindow(flow, passive: _mode.Display == SetupDisplay.Passive);
            _window.Show();
            _windowHandle = new WindowInteropHelper(_window).EnsureHandle();
        }

        // Detect runs on a worker thread: the engine calls back on it, and each callback is handed to the window's thread.
        _ = _calls.DetectAsync();
        application.Run();
    }

    // ---- ISetupEngine: the flow's calls to the engine, each on a worker thread (the engine blocks until its phase ends). ----

    void ISetupEngine.Plan(SetupOperation operation)
    {
        _steps = new StepTracker(operation);
        _ = _calls!.PlanAsync(operation);
    }

    void ISetupEngine.Apply()
    {
        var handle = _windowHandle;
        _ = _calls!.ApplyAsync(handle);
    }

    void ISetupEngine.SetInstallFolder(string folder) => _engine!.SetVariableString(InstallFolderVariable, folder, false);

    void ISetupEngine.Quit(int exitCode) => _exitCode = exitCode;

    // ---- Detect ----

    protected override void OnDetectRelatedBundle(DetectRelatedBundleEventArgs args)
    {
        base.OnDetectRelatedBundle(args);
        if (args.RelationType == RelationType.Upgrade)
        {
            _detection.RelatedVersion(args.Version);
        }
    }

    protected override void OnDetectRelatedMsiPackage(DetectRelatedMsiPackageEventArgs args)
    {
        base.OnDetectRelatedMsiPackage(args);
        _detection.RelatedVersion(args.Version);
    }

    protected override void OnDetectPackageComplete(DetectPackageCompleteEventArgs args)
    {
        base.OnDetectPackageComplete(args);
        if (args.PackageId == MsiPackageId && args.State == PackageState.Present)
        {
            _detection.PackagePresent();
        }
    }

    protected override void OnDetectComplete(DetectCompleteEventArgs args)
    {
        base.OnDetectComplete(args);
        var start = _detection.Build(_mode, DefaultFolder());
        var status = args.Status;
        if (status < 0)
        {
            var log = LogPath();
            OnWindowThread(() => _flow!.DetectFailed(start, status, log));
            return;
        }

        OnWindowThread(() => _flow!.Detected(start));
    }

    // ---- Plan and apply ----

    protected override void OnPlanComplete(PlanCompleteEventArgs args)
    {
        base.OnPlanComplete(args);
        var status = args.Status;
        OnWindowThread(() => _flow!.Planned(status >= 0, status));
    }

    protected override void OnCachePackageBegin(CachePackageBeginEventArgs args)
    {
        base.OnCachePackageBegin(args);
        _steps.Caching();
    }

    protected override void OnExecutePackageBegin(ExecutePackageBeginEventArgs args)
    {
        base.OnExecutePackageBegin(args);
        _steps.Executing();
    }

    protected override void OnExecuteMsiMessage(ExecuteMsiMessageEventArgs args)
    {
        base.OnExecuteMsiMessage(args);
        _engine?.Log(LogLevel.Standard, $"MSI message {args.MessageType} for {args.PackageId}: {args.Message}");
        _steps.Message(args.Message);
        if (args.Data is { } data)
        {
            foreach (var item in data)
            {
                _steps.Message(item);
            }
        }

        CancelIfAsked(args);
    }

    protected override void OnProgress(ProgressEventArgs args)
    {
        base.OnProgress(args);
        var percent = args.OverallPercentage;
        var step = _steps.Current;
        OnWindowThread(() => _flow!.ApplyProgress(percent, step));
        CancelIfAsked(args);
    }

    protected override void OnExecuteProgress(ExecuteProgressEventArgs args)
    {
        base.OnExecuteProgress(args);
        CancelIfAsked(args);
    }

    protected override void OnCacheAcquireProgress(CacheAcquireProgressEventArgs args)
    {
        base.OnCacheAcquireProgress(args);
        CancelIfAsked(args);
    }

    protected override void OnExecuteFilesInUse(ExecuteFilesInUseEventArgs args)
    {
        base.OnExecuteFilesInUse(args);
        _engine?.Log(LogLevel.Standard, "Files in use for " + args.PackageId + ": " + string.Join(", ", args.Files));

        // The engine waits for this answer: the page asks on the window's thread and this thread waits for the click. "Ok" is the answer Windows Installer
        // takes for close-and-continue (Result.Close is not one it knows and crashed the installer service on an upgrade); the tray registered for restart and the finished page starts it again.
        var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        OnWindowThread(() => _flow!.FilesInUse(answered.SetResult));
        var closeAndContinue = !answered.Task.Wait(TimeSpan.FromMinutes(30)) || answered.Task.Result;
        args.Result = closeAndContinue ? Result.Ok : Result.Cancel;
    }

    protected override void OnError(WixToolset.BootstrapperApplicationApi.ErrorEventArgs args)
    {
        base.OnError(args);
        _engine?.Log(LogLevel.Standard, $"Error {args.ErrorCode} from {args.PackageId}: {args.ErrorMessage}");
    }

    protected override void OnApplyComplete(ApplyCompleteEventArgs args)
    {
        base.OnApplyComplete(args);
        var status = args.Status;
        var restart = args.Restart != ApplyRestart.None;
        var log = LogPath();
        OnWindowThread(() => _ = _flow!.AppliedSafeAsync(status, restart, log));
    }

    // ---- helpers ----

    /// <summary>The Burn engine's three blocking phases, as <see cref="EngineCalls"/> calls them.</summary>
    private sealed class EngineApi(IEngine engine) : IEngineApi
    {
        public void Detect() => engine.Detect();

        public void Plan(SetupOperation operation) => engine.Plan(WixMapping.Action(operation));

        public void Apply(IntPtr windowHandle) => engine.Apply(windowHandle);
    }

    private void CancelIfAsked(ResultEventArgs args)
    {
        if (_flow?.CancelRequested == true)
        {
            args.Result = Result.Cancel;
        }
    }

    private void CancelIfAsked(CancellableHResultEventArgs args)
    {
        if (_flow?.CancelRequested == true)
        {
            args.Cancel = true;
        }
    }

    private void OnWindowThread(Action action) => _dispatcher?.BeginInvoke(action);

    private string ThisVersion()
    {
        try
        {
            return _engine?.GetVariableVersion("WixBundleVersion") ?? "0.0.0";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "0.0.0";
        }
    }

    private string DefaultFolder()
    {
        try
        {
            return _engine!.FormatString("[" + InstallFolderVariable + "]");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return @"C:\Program Files\OccipLab Connector";
        }
    }

    private string? LogPath()
    {
        try
        {
            return _engine?.GetVariableString(LogVariable);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
