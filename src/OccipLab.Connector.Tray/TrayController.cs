using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Tray;

/// <summary>
/// What the tray does with the service: refresh the state, pause, resume, stop, pair, run checks, open the logs. All of it goes
/// through <see cref="IConnectorPipeClient"/> (04 section 2a); the tray holds no secret and reads no config of its own. The
/// clock is injected, so the pause times are tested without waiting.
/// </summary>
public sealed class TrayController
{
    private readonly IConnectorPipeClient _client;
    private readonly Func<DateTimeOffset> _now;

    public TrayController(IConnectorPipeClient client, Func<DateTimeOffset>? now = null)
    {
        _client = client;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>The web app's address the service last reported (its <c>webUrl</c> setting), for "Open OccipLab"; null until one is set.</summary>
    public string? WebUrl { get; private set; }

    /// <summary>The service's own status, raw: the pairing window shows the probed GPUs from it before anything is sent.</summary>
    public async Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var status = await _client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        WebUrl = status.WebUrl;
        return status;
    }

    /// <summary>The current view of the service; the not-running view when the pipe is not there.</summary>
    public async Task<TrayStatusViewModel> RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            var status = await _client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            WebUrl = status.WebUrl;
            return new TrayStatusViewModel(status);
        }
        catch (ServiceNotRunningException)
        {
            return TrayStatusViewModel.ServiceNotRunning();
        }
    }

    /// <summary>"Pause new work - until I resume": the pause lasts until the user resumes.</summary>
    public Task PauseUntilResumedAsync(CancellationToken cancellationToken) =>
        _client.PauseAsync(null, cancellationToken);

    /// <summary>"Pause new work - for 1 hour".</summary>
    public Task PauseOneHourAsync(CancellationToken cancellationToken) =>
        _client.PauseAsync(_now().AddHours(1), cancellationToken);

    /// <summary>"Pause new work - until tomorrow": 08:00 the next day, local time.</summary>
    public Task PauseUntilTomorrowAsync(CancellationToken cancellationToken)
    {
        var tomorrow = _now().Date.AddDays(1).AddHours(8);
        return _client.PauseAsync(tomorrow, cancellationToken);
    }

    public Task ResumeAsync(CancellationToken cancellationToken) =>
        _client.ResumeAsync(cancellationToken);

    public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken) =>
        _client.StopCurrentRunAsync(cancellationToken);

    /// <summary>Stop one run (the main window's Stop and Force stop now). Nothing is sent for an empty attempt id.</summary>
    public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken) =>
        _client.StopRunAsync(attemptId, force, cancellationToken);

    public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken) =>
        _client.SetGpuEnabledAsync(uuid, enabled, cancellationToken);

    public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) =>
        _client.RuntimeDownloadAsync(role, cancellationToken);

    public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) =>
        _client.RuntimePauseAsync(role, cancellationToken);

    public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) =>
        _client.RuntimeResumeAsync(role, cancellationToken);

    public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) =>
        _client.RuntimeStopAsync(role, cancellationToken);

    /// <summary>"Pause new work - until" a given time (the pause operation's until argument); the main window uses the three lengths above.</summary>
    public Task PauseUntilAsync(DateTimeOffset until, CancellationToken cancellationToken) =>
        _client.PauseAsync(until, cancellationToken);

    public Task<PairOutcome> PairAsync(string code, string machineName, CancellationToken cancellationToken) =>
        _client.PairAsync(code, machineName, cancellationToken);

    public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken) =>
        _client.RunChecksAsync(cancellationToken);

    public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken) =>
        _client.GetLogsFolderAsync(cancellationToken);

    /// <summary>
    /// The tray's Exit: asks the service to stop (it ends any run as stopped by the user first). A service that is already down is not an error: the
    /// tray simply leaves. A refusal still throws, so the person is told and the tray stays.
    /// </summary>
    public async Task ExitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _client.ShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceNotRunningException)
        {
            // Nothing to stop.
        }
    }

    private const int StartPolls = 20;

    /// <summary>A service that is exiting may take its runs' cancel grace (60 s) and more.</summary>
    private const int ExitPolls = 400;

    private async Task<bool> WaitForPipeToGoAsync(Func<TimeSpan, Task>? delay, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < ExitPolls; attempt++)
        {
            try
            {
                await _client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceNotRunningException)
            {
                return true;
            }
            catch (PipeCallFailedException ex) when (ex.Message != ControlMessages.ShuttingDown)
            {
                return false; // it is running normally after all
            }
            catch (PipeCallFailedException)
            {
                // still exiting
            }

            await (delay ?? (t => Task.Delay(t, cancellationToken)))(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Opening the application starts the service when it is stopped (after Exit, or a stop in Services). Starting a service needs an administrator, so it goes
    /// through the same fixed elevated <c>sc.exe start</c> as the window's "Start it": the person sees one prompt, and a refused prompt changes nothing.
    /// </summary>
    public async Task<ServiceStartResult> EnsureServiceRunningAsync(
        Func<ElevatedStart, Task<ElevatedResult>> runElevated,
        string systemDirectory,
        Func<TimeSpan, Task>? delay = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            return ServiceStartResult.AlreadyRunning;
        }
        catch (ServiceNotRunningException)
        {
            // Stopped: start it below.
        }
        catch (PipeCallFailedException ex) when (ex.Message == ControlMessages.ShuttingDown)
        {
            // An exit is under way: the old service must be gone before a new one can be started, or the start would find it "running" and do nothing.
            if (!await WaitForPipeToGoAsync(delay, cancellationToken).ConfigureAwait(false))
            {
                return ServiceStartResult.Failed;
            }
        }
        catch (PipeCallFailedException)
        {
            return ServiceStartResult.AlreadyRunning; // it answered, with a refusal: it is there
        }

        var result = await runElevated(SafeLaunch.StartServiceStart(systemDirectory)).ConfigureAwait(false);
        if (result.Outcome == ElevatedOutcome.Cancelled)
        {
            return ServiceStartResult.Declined;
        }

        if (result.Outcome != ElevatedOutcome.Done)
        {
            return ServiceStartResult.Failed;
        }

        // The service needs a moment to open its pipe.
        for (var attempt = 0; attempt < StartPolls; attempt++)
        {
            try
            {
                await _client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                return ServiceStartResult.Started;
            }
            catch (ServiceNotRunningException)
            {
                await (delay ?? (t => Task.Delay(t, cancellationToken)))(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (PipeCallFailedException)
            {
                return ServiceStartResult.Started;
            }
        }

        return ServiceStartResult.Failed;
    }
}

/// <summary>How "open the application starts the service" ended.</summary>
public enum ServiceStartResult
{
    /// <summary>The service answered: nothing to start.</summary>
    AlreadyRunning,

    /// <summary>The service was stopped and now answers.</summary>
    Started,

    /// <summary>The administrator prompt was refused: nothing changed, and the window says the service is not running.</summary>
    Declined,

    /// <summary>The start failed or the service did not come up in time (it may not be installed).</summary>
    Failed,
}
