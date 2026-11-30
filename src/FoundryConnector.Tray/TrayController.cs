using FoundryConnector.Ipc;

namespace FoundryConnector.Tray;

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

    /// <summary>The web app's address the service last reported (its <c>webUrl</c> setting), for "Open Foundry"; null until one is set.</summary>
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
}
