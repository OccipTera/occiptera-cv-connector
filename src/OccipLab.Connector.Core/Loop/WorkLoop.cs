using System.Collections.Concurrent;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Config;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Workloop;

/// <summary>What the tray and <c>status</c> show (04 section 2a). The snapshot never holds a secret.</summary>
public enum LoopState
{
    NotPaired,
    Idle,
    Preparing,
    Busy,
    Paused,
    NeedsAttention,
}

/// <summary>The run the loop is working on right now, if any.</summary>
public sealed record CurrentRun(string JobId, string AttemptId, string Kind);

/// <summary>
/// One run the loop holds, for the window: the name and progress are what the server last said in a heartbeat answer (absent for an API that does not say).
/// <see cref="Started"/> is false while the runtime is still being fetched; <see cref="GpuUuids"/> are the GPUs it holds. Never a token, a key or a path.
/// </summary>
public sealed record RunSnapshot(
    string AttemptId,
    string JobId,
    string Kind,
    string? JobName,
    double? Percent,
    string? Stage,
    int? CurrentFrame,
    int? TotalFrames,
    bool Started,
    bool Stopping,
    DateTimeOffset StartedAt,
    IReadOnlyList<string> GpuUuids);

/// <summary>A point-in-time view of the loop for the tray and <c>status</c>: never a credential, token or bundle key.</summary>
public sealed record LoopSnapshot(LoopState State, CurrentRun? CurrentRun, string? LastError, IReadOnlyList<RunSnapshot>? Runs = null);

/// <summary>
/// The work loop (04 section 3), fully driven by the injected clock and cancellation: heartbeat, offer, long poll, validation,
/// bundle, start, watch, release and stopped. It knows no workload: it acts only on the assignment's role, version, GPUs, limits
/// and the fixed environment names. Every wait goes through <see cref="IClock"/>; every external call goes through an interface.
/// </summary>
public sealed class WorkLoop : IAsyncDisposable
{
    /// <summary>
    /// With <c>gpu.minFreeVramMb</c> unset (0), the loop asks for a GPU with at least this much free: the design's "the workload
    /// minimum plus 1 GB" decided as a constant, because the loop knows no workload and the server's per-kind minimum is not in the
    /// offer. 1 GB is the documented default.
    /// </summary>
    public const int DefaultMinFreeVramMb = 1024;

    private const int BundleTries = 3;
    private const int DefaultCancelGraceSeconds = 60;
    private const int LogTailMaxBytes = 4096;

    /// <summary>
    /// The sleep between two ticks when the long poll came back empty: short, so a machine with no work stays responsive to
    /// heartbeats and state changes; the long poll itself is where the waiting happens.
    /// </summary>
    public const int IdleTickSeconds = 2;

    /// <summary>While any run is active the heartbeat is at least this often (design 25 section 6), so the window's progress is at most this old.</summary>
    public const int ActiveHeartbeatSeconds = 10;

    private readonly IConnectorApi _api;
    private readonly IGpuProbe _probe;
    private readonly IWorkloadRuntime _runtime;
    private readonly IAssignmentValidator _validator;
    private readonly IPowerRequest _power;
    private readonly IConfigStore _configStore;
    private readonly ISecretStore _secrets;
    private readonly string _version;
    private readonly ILog _log;
    private readonly IClock _clock;

    private readonly ConcurrentDictionary<string, ActiveRun> _runs = new();
    private readonly List<Task> _watches = [];
    private readonly object _watchesGate = new();

    private ConnectorConfig _config = ConnectorConfig.Default;
    private string _platform = "win-x64";
    private int _freeRamMb;
    private int _freeDiskGb;
    private int _pollSeconds = 25;
    private int _heartbeatSeconds = 30;
    private DateTimeOffset _lastHeartbeatAt = DateTimeOffset.MinValue;
    private IReadOnlyDictionary<string, string> _expectedBundles = new Dictionary<string, string>();
    private IReadOnlyList<string> _serverKinds = [];
    private LoopState _state = LoopState.NotPaired;
    private string? _lastError;
    private bool _updateRequired;
    private volatile bool _stopRequested;
    private volatile bool _unpaired;
    private volatile bool _exiting;
    private bool _disposed;
    private volatile IReadOnlyDictionary<string, RunInfo> _runInfo = new Dictionary<string, RunInfo>();

    public WorkLoop(
        IConnectorApi api,
        IGpuProbe probe,
        IWorkloadRuntime runtime,
        IAssignmentValidator validator,
        IPowerRequest power,
        IConfigStore configStore,
        ISecretStore secrets,
        string version,
        ILog log,
        IClock clock)
    {
        _api = api;
        _probe = probe;
        _runtime = runtime;
        _validator = validator;
        _power = power;
        _configStore = configStore;
        _secrets = secrets;
        _version = version;
        _log = log;
        _clock = clock;
    }

    /// <summary>What the machine reports as its platform, for example <c>win-x64</c> (02 section 4).</summary>
    public string Platform { get; set; } = "win-x64";

    /// <summary>Free RAM in megabytes, as the machine reports it (02 section 4).</summary>
    public int FreeRamMb { get; set; }

    /// <summary>Free disk in gigabytes, as the machine reports it (02 section 4).</summary>
    public int FreeDiskGb { get; set; }

    /// <summary>Development mode (<c>run --dev</c>): the validator then also accepts a local, non-TLS API address. Never set in a release start.</summary>
    public bool Development { get; set; }

    /// <summary>
    /// The download manager. When set, an assignment's runtime is fetched through it (so the window shows the download and a download the user paused
    /// is resumed), the heartbeat's expected versions are handed to it, and the heartbeat's <c>preparing</c> carries its real megabytes. Without it the
    /// runtime is fetched directly, as before.
    /// </summary>
    public IRuntimeDownloads? Downloads { get; set; }

    public LoopSnapshot Snapshot
    {
        get
        {
            var info = _runInfo;
            var runs = _runs.Values
                .OrderBy(r => r.StartedAt)
                .Select(r =>
                {
                    info.TryGetValue(r.Assignment.AttemptId, out var named);
                    return new RunSnapshot(
                        r.Assignment.AttemptId, r.Assignment.JobId, r.Assignment.Kind, named?.JobName, named?.Percent, named?.Stage,
                        named?.CurrentFrame, named?.TotalFrames, r.Process is not null, r.Stopping, r.StartedAt, r.Assignment.GpuUuids);
                })
                .ToList();
            var first = runs.FirstOrDefault();
            return new LoopSnapshot(
                _state,
                first is null ? null : new CurrentRun(first.JobId, first.AttemptId, first.Kind),
                _lastError,
                runs);
        }
    }

    /// <summary>
    /// The connector is about to exit: no new work is claimed and one that arrives late is put back in line, so the runs can be ended as stopped by the user
    /// before the loop is told to stop. Nothing is written to the config: the person's pause setting is untouched.
    /// </summary>
    public void BeginExit() => _exiting = true;

    /// <summary>
    /// The machine was unpaired: every run held is stopped, the loop ends at its next check (after the poll in progress) through the normal shutdown path,
    /// and the state is <see cref="LoopState.NotPaired"/> with no error. The loop can be started again once a new credential exists.
    /// </summary>
    public void ResetAfterUnpair()
    {
        _unpaired = true;
        StopCurrentRun();
        _state = LoopState.NotPaired;
        _lastError = null;
    }

    /// <summary>The tray's "Stop the current run": every run held is asked to cancel and ends as <c>user_stopped</c>.</summary>
    public void StopCurrentRun()
    {
        foreach (var attemptId in _runs.Keys)
        {
            StopRun(attemptId, force: false);
        }
    }

    /// <summary>
    /// Stops one run as the user's stop: the server is told <c>user_stopped</c> first, the worker is asked to cancel and given its cancel grace; with
    /// <paramref name="force"/> its whole process tree is killed at once (after the report), and a run still fetching its runtime is settled as
    /// a preparing stop. False when the loop holds no such run.
    /// </summary>
    public bool StopRun(string attemptId, bool force)
    {
        if (!_runs.TryGetValue(attemptId, out var run))
        {
            return false;
        }

        run.UserStopRequested = true;
        run.Stopping = true;
        if (force)
        {
            run.ForceKill.TrySetResult();
        }

        try
        {
            run.CancelSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return false; // the run was settled between the lookup and the cancel
        }

        return true;
    }

    /// <summary>The heartbeat interval now: the server's, but at most <see cref="ActiveHeartbeatSeconds"/> while a run is active.</summary>
    private int EffectiveHeartbeatSeconds => _runs.IsEmpty ? _heartbeatSeconds : Math.Min(_heartbeatSeconds, ActiveHeartbeatSeconds);

    /// <summary>
    /// The loop (04 section 3). Returns when <paramref name="cancellationToken"/> is cancelled (the connector is shutting down) or
    /// the credential is revoked.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // A run after an unpair or a revocation starts clean: the shutdown of the one before set these for good.
        _unpaired = false;
        _stopRequested = false;
        _config = await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        _platform = Platform;
        _freeRamMb = FreeRamMb;
        _freeDiskGb = FreeDiskGb;

        var credential = await _secrets.LoadCredentialAsync(cancellationToken).ConfigureAwait(false);
        if (credential is null || credential.Value.IsEmpty)
        {
            _state = LoopState.NotPaired;
            _log.Info("the machine is not paired; the loop is idle");
            return;
        }

        _state = LoopState.Idle;
        _log.Info("the work loop is running");
        try
        {
            await SendHeartbeatAsync("start-up", cancellationToken).ConfigureAwait(false);
        }
        catch (ConnectorApiException ex) when (ex.Revoked)
        {
            await HandleRevokedAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            if (_stopRequested || _unpaired)
            {
                break;
            }

            try
            {
                await TickAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ConnectorApiException ex) when (ex.Revoked)
            {
                await HandleRevokedAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (ConnectorApiException ex) when (ex.UpdateRequired)
            {
                _updateRequired = true;
                _state = LoopState.NeedsAttention;
                _lastError = "the server needs a newer connector; update the connector and it will take work again";
                _log.Warning(_lastError);
                // Keep heartbeating so the web app still sees the machine while it waits for the update.
                await MaybeHeartbeatAsync("update required", cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _lastError = "the loop hit a problem and will try again: " + Describe(ex);
                _log.Fatal(_lastError);
                await SafeDelayAsync(TimeSpan.FromSeconds(_pollSeconds), cancellationToken).ConfigureAwait(false);
            }

            if (_stopRequested || _unpaired)
            {
                break;
            }

            // The long poll already waited for work; a short sleep keeps the next heartbeat and probe close to the design's cadence.
            await SafeDelayAsync(TimeSpan.FromSeconds(IdleTickSeconds), cancellationToken).ConfigureAwait(false);
        }

        await ShutdownAsync(cancellationToken).ConfigureAwait(false);
        if (_unpaired)
        {
            // The tick that was in progress may have set another state on its way out.
            _state = LoopState.NotPaired;
            _lastError = null;
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        // The config is re-read each tick so pause, resume and config set take effect without a restart.
        _config = await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        _platform = Platform;
        _freeRamMb = FreeRamMb;
        _freeDiskGb = FreeDiskGb;

        if (_updateRequired)
        {
            // The server asked for an update: stop taking work, but keep heartbeating so the web app still sees the machine.
            _state = LoopState.NeedsAttention;
            await MaybeHeartbeatAsync("update required", cancellationToken).ConfigureAwait(false);
            await SafeDelayAsync(TimeSpan.FromSeconds(EffectiveHeartbeatSeconds), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_exiting)
        {
            await SafeDelayAsync(TimeSpan.FromSeconds(IdleTickSeconds), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_config.Paused && _config.PausedUntil is { } pausedUntil && _clock.UtcNow >= pausedUntil)
        {
            // A pause with an end that has passed is over: both settings are cleared, so the status and the next start agree.
            _config = (await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false)) with { Paused = false, PausedUntil = null };
            await _configStore.SaveAsync(_config, cancellationToken).ConfigureAwait(false);
            _log.Info("the pause has ended; the machine takes work again");
        }

        if (_config.IsPausedAt(_clock.UtcNow))
        {
            _state = LoopState.Paused;
            await MaybeHeartbeatAsync("paused", cancellationToken).ConfigureAwait(false);
            var wait = TimeSpan.FromSeconds(EffectiveHeartbeatSeconds);
            if (_config.PausedUntil is { } end && end - _clock.UtcNow < wait)
            {
                wait = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((end - _clock.UtcNow).TotalSeconds)));
            }

            await SafeDelayAsync(wait, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_power.OnBattery && !_config.PowerAllowOnBattery)
        {
            _state = LoopState.Idle;
            await MaybeHeartbeatAsync("on battery", cancellationToken).ConfigureAwait(false);
            await SafeDelayAsync(TimeSpan.FromSeconds(EffectiveHeartbeatSeconds), cancellationToken).ConfigureAwait(false);
            return;
        }

        var gpus = await _probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var freeGpus = OfferGpus(_config, gpus);
        var freeSlots = Math.Max(0, _config.Concurrency - _runs.Count);

        if (freeSlots == 0)
        {
            _state = LoopState.Busy;
            await MaybeHeartbeatAsync("all slots busy", cancellationToken).ConfigureAwait(false);
            await SafeDelayAsync(TimeSpan.FromSeconds(Math.Min(_pollSeconds, EffectiveHeartbeatSeconds)), cancellationToken).ConfigureAwait(false);
            return;
        }

        await MaybeHeartbeatAsync(null, cancellationToken).ConfigureAwait(false);
        if (_updateRequired)
        {
            return; // the server asked for an update; the next tick heartbeats only
        }

        var offer = new OfferRequest(
            FreeGpus: freeGpus,
            FreeRamMb: _freeRamMb,
            FreeDiskGb: _freeDiskGb,
            FreeSlots: freeSlots,
            Roles: _runtime.Roles.Distinct().OrderBy(r => r, StringComparer.Ordinal).ToList(),
            Kinds: AcceptedKinds(_config, _serverKinds));

        var assignment = await _api.NextAssignmentAsync(offer, cancellationToken).ConfigureAwait(false);
        if (assignment is null)
        {
            _state = LoopState.Idle;
            return;
        }

        await TakeAssignmentAsync(assignment, freeGpus, cancellationToken).ConfigureAwait(false);
    }

    private static List<FreeGpu> OfferGpus(ConnectorConfig config, IReadOnlyList<GpuInfo> gpus)
    {
        var minimum = config.MinFreeVramMb > 0 ? config.MinFreeVramMb : DefaultMinFreeVramMb;
        return gpus
            .Where(g => !config.IsGpuDisabled(g.Uuid))
            .Where(g => config.AllowedGpuUuids.Count == 0
                || config.AllowedGpuUuids.Any(a => string.Equals(a, g.Uuid, StringComparison.OrdinalIgnoreCase)))
            .Where(g => g.FreeVramMb >= minimum)
            .Select(g => new FreeGpu(g.Uuid, g.FreeVramMb))
            .ToList();
    }

    private static IReadOnlyList<string> AcceptedKinds(ConnectorConfig config, IReadOnlyList<string> serverKinds)
    {
        // The server lists the kinds it will send this machine; the config's workloads can only narrow that list, never widen it.
        if (config.Workloads.Count == 0)
        {
            return serverKinds;
        }

        return serverKinds.Where(k => config.Workloads.Contains(k, StringComparer.Ordinal)).ToList();
    }

    private async Task TakeAssignmentAsync(Assignment assignment, IReadOnlyList<FreeGpu> freeGpus, CancellationToken cancellationToken)
    {
        var context = new ValidationContext(
            RunnableRoles: new HashSet<string>(_runtime.Roles, StringComparer.Ordinal),
            AcceptedKinds: new HashSet<string>(AcceptedKinds(_config, _serverKinds), StringComparer.Ordinal),
            FreeGpuUuids: new HashSet<string>(freeGpus.Select(g => g.Uuid), StringComparer.Ordinal),
            ExpectedBundleVersions: _expectedBundles,
            ApiBaseUrl: new Uri(_config.ApiBaseUrl),
            Development: Development);

        if (_exiting)
        {
            // Claimed just as the connector was exiting: back in line for another machine.
            _log.Info($"the assignment for job {assignment.JobId} was not taken: the connector is exiting");
            await ReleaseSafelyAsync(assignment.AttemptId, ReleaseReasons.ConnectorShutdown, cancellationToken).ConfigureAwait(false);
            return;
        }

        var verdict = _validator.Validate(assignment, context);
        if (!verdict.Ok)
        {
            _log.Warning($"the assignment for job {assignment.JobId} was refused: {verdict.Detail}");
            await ReleaseSafelyAsync(assignment.AttemptId, verdict.ReleaseReason ?? ReleaseReasons.RuntimeUnavailable, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // A GPU assignment holds its GPUs until the run ends; a CPU-only assignment holds a slot only.
        var heldGpus = assignment.GpuUuids;
        var run = new ActiveRun(assignment, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken), _clock.UtcNow);
        _runs[assignment.AttemptId] = run;
        _state = LoopState.Preparing;
        _log.Info($"taking job {assignment.JobId} ({assignment.Kind})");

        for (var attempt = 1; attempt <= BundleTries; attempt++)
        {
            try
            {
                if (Downloads is { } downloads)
                {
                    await AwaitDownloadAsync(
                        downloads.EnsureForRunAsync(
                            assignment.Runtime.Role, assignment.Runtime.Version, assignment.AttemptId, assignment.Kind, run.CancelSource.Token),
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _runtime.EnsureBundleAsync(assignment.Runtime.Role, assignment.Runtime.Version, null, run.CancelSource.Token)
                        .ConfigureAwait(false);
                }

                break;
            }
            catch (BundleInvalidException ex)
            {
                _lastError = $"the bundle for {assignment.Runtime.Role} {assignment.Runtime.Version} is not valid: {Describe(ex)}";
                _log.Fatal(_lastError);
                _runs.TryRemove(assignment.AttemptId, out _);
                await ReleaseSafelyAsync(assignment.AttemptId, ReleaseReasons.BundleInvalid, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (run.CancelSource.IsCancellationRequested)
            {
                await SettlePreparingRunAsync(run, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                _lastError = $"the bundle for {assignment.Runtime.Role} {assignment.Runtime.Version} could not be downloaded (try {attempt} of {BundleTries}): {Describe(ex)}";
                _log.Warning(_lastError);
                if (attempt == BundleTries)
                {
                    _runs.TryRemove(assignment.AttemptId, out _);
                    await ReleaseSafelyAsync(assignment.AttemptId, ReleaseReasons.BundleDownloadFailed, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
        }

        // The bundle is ready; the GPUs must still be free, or the user took them while the download ran.
        if (heldGpus.Count > 0)
        {
            // The user may have turned a GPU off while the runtime downloaded: the config is read again, and the GPUs are looked at as they are now.
            try
            {
                _config = await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                _log.Warning($"the config could not be read again before job {assignment.JobId} started: {Describe(ex)}");
            }

            var now = _probe is CachedGpuProbe cached
                ? await cached.ProbeFreshAsync(cancellationToken).ConfigureAwait(false)
                : await _probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
            var minimum = _config.MinFreeVramMb > 0 ? _config.MinFreeVramMb : DefaultMinFreeVramMb;
            var stillFree = heldGpus.All(uuid =>
                !_config.IsGpuDisabled(uuid)
                && now.Any(g => string.Equals(g.Uuid, uuid, StringComparison.OrdinalIgnoreCase) && g.FreeVramMb >= minimum));
            if (!stillFree)
            {
                _lastError = $"a GPU for job {assignment.JobId} is no longer free or was turned off";
                _log.Warning(_lastError);
                _runs.TryRemove(assignment.AttemptId, out _);
                await ReleaseSafelyAsync(assignment.AttemptId, ReleaseReasons.GpuUnavailable, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        IRunningProcess process;
        try
        {
            process = await _runtime.StartAsync(assignment, run.CancelSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.CancelSource.IsCancellationRequested)
        {
            await SettlePreparingRunAsync(run, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            _lastError = $"the worker for job {assignment.JobId} could not be started: {Describe(ex)}";
            _log.Fatal(_lastError);
            _runs.TryRemove(assignment.AttemptId, out _);
            await ReleaseSafelyAsync(assignment.AttemptId, ReleaseReasons.RuntimeUnavailable, cancellationToken).ConfigureAwait(false);
            return;
        }

        run.Process = process;
        _state = LoopState.Busy;
        _log.Info($"job {assignment.JobId} is running");
        var watch = WatchAsync(run, cancellationToken);
        lock (_watchesGate)
        {
            _watches.Add(watch);
        }
    }

    /// <summary>
    /// Watches one started run until it is settled: a clean exit sends nothing, any other end gets the stopped report, and a
    /// run that is cancelled without exiting is given its cancel grace and then killed. This never throws: a watcher that dies
    /// would leave a run unsettled.
    /// </summary>
    private async Task WatchAsync(ActiveRun run, CancellationToken loopToken)
    {
        var assignment = run.Assignment;
        var process = run.Process;
        if (process is null)
        {
            return;
        }

        IDisposable? powerHold = null;
        try
        {
            powerHold = _power.HoldSystemAwake($"run {assignment.AttemptId}");
            try
            {
                var exit = await process.WaitAsync(run.CancelSource.Token).ConfigureAwait(false);
                await FinishRunAsync(run, exit, loopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The worker did not exit on its own: a stop, a shutdown or the loop's own cancellation.
                await StopWorkerAsync(run, process, loopToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _lastError = $"the run for job {assignment.JobId} could not be settled: {Describe(ex)}";
            _log.Fatal(_lastError);
        }
        finally
        {
            powerHold?.Dispose();
            // The run is over: releasing its process deletes the run folder, which holds the decrypted code. Whatever the exit.
            try
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log.Warning($"the run folder of job {assignment.JobId} could not be cleaned up: {Describe(ex)}");
            }

            _runs.TryRemove(assignment.AttemptId, out _);
            lock (_watchesGate)
            {
                _watches.RemoveAll(w => w.IsCompleted);
            }

            if (_runs.IsEmpty && !_stopRequested && !_updateRequired)
            {
                _state = LoopState.Idle;
            }
        }
    }

    /// <summary>
    /// A run that has to stop (the user's Stop, a shutdown). A stop the user asked for is reported first, so the server ends the run as
    /// cancelled at once and the worker finds its lease gone on its next heartbeat; then the worker is given the assignment's cancel grace on the
    /// injectable clock, and if it is still there when the grace ends its whole tree is killed (04 section 3).
    /// </summary>
    private async Task StopWorkerAsync(ActiveRun run, IRunningProcess process, CancellationToken loopToken)
    {
        var assignment = run.Assignment;
        if (run.UserStopRequested && !_stopRequested && !run.Reported)
        {
            await ReportStoppedAsync(run, 0, StopReasons.UserStopped, string.Empty, loopToken).ConfigureAwait(false);
        }

        var exited = process.WaitAsync(CancellationToken.None);
        // The grace is the worker's own time: the connector shutting down must not cut it short, only the worker exiting ends the wait.
        // A force stop (now, or pressed while the grace runs) ends it at once.
        using var graceOver = new CancellationTokenSource();
        var grace = _clock.DelayAsync(TimeSpan.FromSeconds(assignment.CancelGraceSeconds ?? DefaultCancelGraceSeconds), graceOver.Token);
        var first = await Task.WhenAny(exited, grace, run.ForceKill.Task).ConfigureAwait(false);
        await graceOver.CancelAsync().ConfigureAwait(false);
        if (ReferenceEquals(first, exited))
        {
            await FinishRunAsync(run, await exited.ConfigureAwait(false), loopToken).ConfigureAwait(false);
            return;
        }

        // The grace is over, or the user forced the stop (or the connector is going down): nothing may outlive the run.
        process.KillTree();
        await FinishRunAsync(run, null, loopToken).ConfigureAwait(false);
    }

    private async Task FinishRunAsync(ActiveRun run, ProcessExit? exit, CancellationToken loopToken)
    {
        var assignment = run.Assignment;
        if (run.Reported)
        {
            _log.Info($"job {assignment.JobId} ended after the stop was reported");
            return;
        }

        // A clean exit means the worker reported complete or fail itself; the connector sends nothing.
        if (exit is not null && exit.ExitCode == 0)
        {
            _log.Info($"job {assignment.JobId} finished");
            return;
        }

        var (reason, exitCode) = ClassifyExit(run, exit, loopToken);
        var logTail = LogSanitizer.Tail(exit?.OutputTail ?? string.Empty, LogTailMaxBytes);
        // The worker's last words, already sanitized, also go to the connector's own log: without them a crash on a user's machine says only
        // "crashed". One line, at most 1500 characters.
        var lastOutput = logTail.Length == 0 ? string.Empty : "; its last output: " + string.Join(" | ", logTail.Split('\n', StringSplitOptions.RemoveEmptyEntries)).Replace("\r", string.Empty);
        if (lastOutput.Length > 1500)
        {
            lastOutput = lastOutput[^1500..];
        }

        _log.Warning($"job {assignment.JobId} stopped without reporting: {reason}{lastOutput}");
        await ReportStoppedAsync(run, exitCode, reason, logTail, loopToken).ConfigureAwait(false);
    }

    private async Task ReportStoppedAsync(ActiveRun run, int exitCode, string reason, string logTail, CancellationToken loopToken)
    {
        var assignment = run.Assignment;
        run.Reported = true;
        using var limit = new CancellationTokenSource(SettleLimit);
        try
        {
            await _api.StoppedAsync(assignment.AttemptId, new StoppedRequest(exitCode, reason, logTail), limit.Token).ConfigureAwait(false);
        }
        catch (ConnectorApiException ex) when (ex.StatusCode is 404 or 409)
        {
            // The server no longer holds this run as active: the worker reported its own end (a failure it told the server about exits non-zero
            // too), so there is nothing to add. Not an error of the connector's.
            _log.Info($"job {assignment.JobId} had already ended on the server; the stopped report was not needed");
        }
        catch (Exception ex)
        {
            _lastError = $"the stopped report for job {assignment.JobId} could not be sent: {Describe(ex)}";
            _log.Fatal(_lastError);
        }
    }

    private (string Reason, int ExitCode) ClassifyExit(ActiveRun run, ProcessExit? exit, CancellationToken loopToken)
    {
        if (exit is null)
        {
            if (_stopRequested)
            {
                return (StopReasons.Cancelled, 0);
            }

            if (run.UserStopRequested)
            {
                return (StopReasons.UserStopped, 0);
            }

            if (loopToken.IsCancellationRequested)
            {
                return (StopReasons.Cancelled, 0);
            }

            return (StopReasons.Cancelled, 0);
        }

        if (exit.DiskLimitExceeded)
        {
            return (StopReasons.DiskLimit, exit.ExitCode);
        }

        if (exit.KilledByTimeout)
        {
            return (StopReasons.Timeout, exit.ExitCode);
        }

        if (exit.OutOfMemory)
        {
            return (StopReasons.Oom, exit.ExitCode);
        }

        if (exit.ExitCode != 0)
        {
            return (StopReasons.Crashed, exit.ExitCode);
        }

        // Exit code 0 without a report: the worker was asked to stop and obeyed.
        return (run.UserStopRequested ? (StopReasons.UserStopped, 0) : (StopReasons.Cancelled, 0));
    }

    private async Task MaybeHeartbeatAsync(string? stateChange, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        if (stateChange is null && now - _lastHeartbeatAt < TimeSpan.FromSeconds(EffectiveHeartbeatSeconds))
        {
            return;
        }

        await SendHeartbeatAsync(stateChange, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendHeartbeatAsync(string? stateChange, CancellationToken cancellationToken)
    {
        var gpus = await _probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var running = _runs.Values
            .Where(r => r.Process is not null)
            .Select(r => new RunningRun(r.Assignment.JobId, r.Assignment.AttemptId, "running"))
            .ToList();
        var preparing = _runs.Values.FirstOrDefault(r => r.Process is null);
        var request = new HeartbeatRequest(
            ConnectorVersion: _version,
            Status: _state switch
            {
                LoopState.Paused => "paused",
                LoopState.Busy or LoopState.Preparing => "busy",
                _ => "idle",
            },
            Running: running,
            Preparing: preparing is null ? null : PreparingOf(preparing.Assignment.Runtime),
            Capabilities: new Capabilities(
                Gpus: gpus.Select(g => _config.IsGpuDisabled(g.Uuid) ? g with { Disabled = true } : g).ToList(),
                Platform: _platform,
                DiskFreeGb: _freeDiskGb,
                MaxConcurrentRuns: _config.Concurrency,
                Workloads: AcceptedKinds(_config, _serverKinds)));

        var answer = await _api.HeartbeatAsync(request, cancellationToken).ConfigureAwait(false);
        _lastHeartbeatAt = _clock.UtcNow;
        _pollSeconds = answer.PollSeconds > 0 ? answer.PollSeconds : _pollSeconds;
        _heartbeatSeconds = answer.HeartbeatSeconds > 0 ? answer.HeartbeatSeconds : _heartbeatSeconds;
        _expectedBundles = answer.Bundles;
        Downloads?.Expect(answer.Bundles ?? new Dictionary<string, string>());
        _serverKinds = answer.Kinds;
        _runInfo = RunInfoByAttempt(answer.Runs);

        if (answer.Revoked)
        {
            // The caller settles the revocation once: deleting the credential and stopping the loop.
            throw new ConnectorApiException(401, "connector.revoked", "the credential was revoked");
        }

        if (string.Equals(answer.Message, "update_required", StringComparison.Ordinal) && !_updateRequired)
        {
            _updateRequired = true;
            _state = LoopState.NeedsAttention;
            _lastError = "the server needs a newer connector; update the connector and it will take work again";
            _log.Warning(_lastError);
        }
    }

    /// <summary>
    /// Waits for a run's download, and keeps the heartbeat going meanwhile: a runtime of several gigabytes takes minutes, and the server, the web app and the
    /// window must keep hearing how far it is (the heartbeat's <c>preparing</c>). A heartbeat that fails here is logged and tried again; the tick that follows
    /// deals with a revoked credential.
    /// </summary>
    private async Task AwaitDownloadAsync(Task download, CancellationToken loopToken)
    {
        while (!download.IsCompleted)
        {
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(loopToken);
            var pause = SafeDelayAsync(TimeSpan.FromSeconds(EffectiveHeartbeatSeconds), wake.Token);
            var first = await Task.WhenAny(download, pause).ConfigureAwait(false);
            await wake.CancelAsync().ConfigureAwait(false);
            if (ReferenceEquals(first, download) || loopToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await MaybeHeartbeatAsync(null, loopToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                _log.Warning($"a heartbeat during the download of the runtime failed: {Describe(ex)}");
            }
        }

        await download.ConfigureAwait(false);
    }

    /// <summary>The heartbeat's <c>preparing</c> for a run still fetching its runtime: the real megabytes when the download manager has them, else zeros.</summary>
    private Preparing PreparingOf(RuntimeSpec runtime)
    {
        var progress = Downloads?.GetProgress(runtime.Role);
        return progress is not null && string.Equals(progress.Version, runtime.Version, StringComparison.Ordinal)
            ? new Preparing(runtime.Role, runtime.Version, progress.DoneMb, progress.TotalMb)
            : new Preparing(runtime.Role, runtime.Version, 0, 0);
    }

    private static Dictionary<string, RunInfo> RunInfoByAttempt(IReadOnlyList<RunInfo>? runs)
    {
        var byAttempt = new Dictionary<string, RunInfo>(StringComparer.Ordinal);
        foreach (var run in runs ?? [])
        {
            if (!string.IsNullOrEmpty(run.AttemptId))
            {
                byAttempt[run.AttemptId] = run;
            }
        }

        return byAttempt;
    }

    private async Task HandleRevokedAsync(CancellationToken cancellationToken)
    {
        if (_unpaired)
        {
            // The machine was unpaired here: the revocation is the server agreeing, and the credential on disk may already be a new pairing.
            _log.Info("the server revoked the credential after the machine was unpaired here; nothing more to do");
            return;
        }

        _state = LoopState.NeedsAttention;
        _lastError = "the credential was revoked by the server; pair the machine again";
        _log.Warning(_lastError);
        try
        {
            await _secrets.DeleteCredentialAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Fatal($"the revoked credential could not be deleted: {Describe(ex)}");
        }
    }

    /// <summary>
    /// Shutdown (04 section 3): stop taking work, give each running worker its cancel grace (its watcher does the waiting and the
    /// killing), and release a run that never started as <c>connector_shutdown</c>. A started run is left to the server, whose
    /// lease puts it back in line.
    /// </summary>
    internal async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        _stopRequested = true;
        if (!_unpaired)
        {
            // After an unpairing there is no credential to send it with, and the server has already forgotten the machine.
            try
            {
                using var limit = new CancellationTokenSource(SettleLimit);
                await SendHeartbeatAsync("shutting down", limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log.Warning($"the last heartbeat before shutdown could not be sent: {Describe(ex)}");
            }
        }

        foreach (var run in _runs.Values.ToList())
        {
            run.CancelSource.Cancel();
            if (run.Process is null)
            {
                await ReleaseSafelyAsync(run.Assignment.AttemptId, ReleaseReasons.ConnectorShutdown, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // The watchers settle the started runs: grace, then kill, then the stopped report.
        foreach (var watch in _watches.ToList())
        {
            try
            {
                await watch.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A watcher that cannot finish still leaves the run settled or the lease expiring; the loop is going down.
            }
        }

        _log.Info("the work loop has stopped");
    }

    /// <summary>
    /// A run that was stopped before its worker started: the server already holds it, so it is settled, not dropped. A user's Stop ends it as
    /// <c>user_stopped</c> (the server cancels it); a shutdown puts it back in line as <c>connector_shutdown</c>.
    /// </summary>
    private async Task SettlePreparingRunAsync(ActiveRun run, CancellationToken loopToken)
    {
        _runs.TryRemove(run.Assignment.AttemptId, out _);
        if (run.UserStopRequested && !_stopRequested && !loopToken.IsCancellationRequested)
        {
            await ReportStoppedAsync(run, 0, StopReasons.UserStopped, string.Empty, loopToken).ConfigureAwait(false);
        }
        else
        {
            await ReleaseSafelyAsync(run.Assignment.AttemptId, ReleaseReasons.ConnectorShutdown, loopToken).ConfigureAwait(false);
        }

        run.CancelSource.Dispose();
    }

    /// <summary>
    /// How long a report to the server about a settled run may take. It is its own limit, not the loop's token: at shutdown the loop's token is
    /// already cancelled, and the reports that say how each run ended are exactly what must still go out.
    /// </summary>
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(15);

    private async Task ReleaseSafelyAsync(string attemptId, string reason, CancellationToken loopToken)
    {
        using var limit = new CancellationTokenSource(SettleLimit);
        try
        {
            await _api.ReleaseAsync(attemptId, new ReleaseRequest(reason), limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _lastError = $"the release for {attemptId} could not be sent: {Describe(ex)}";
            _log.Fatal(_lastError);
        }
    }

    /// <summary>An exception's text for a log line or the status: whatever came from the network or a worker is redacted first.</summary>
    private static string Describe(Exception ex) => LogSanitizer.Redact(ex.Message);

    private async Task SafeDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await _clock.DelayAsync(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The loop is shutting down; the caller's loop condition ends it.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var run in _runs.Values)
        {
            run.CancelSource.Cancel();
            if (run.Process is not null)
            {
                run.Process.KillTree();
                await run.Process.DisposeAsync().ConfigureAwait(false);
            }

            run.CancelSource.Dispose();
        }
    }

    private sealed class ActiveRun(Assignment assignment, CancellationTokenSource cancelSource, DateTimeOffset startedAt)
    {
        public DateTimeOffset StartedAt { get; } = startedAt;

        /// <summary>The user asked for this run, and only this run, to stop.</summary>
        public volatile bool UserStopRequested;

        /// <summary>A stop is under way (the window shows "Stopping").</summary>
        public volatile bool Stopping;

        /// <summary>Completes when the user forces the stop: the worker's tree is killed without waiting out the grace.</summary>
        public TaskCompletionSource ForceKill { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Assignment Assignment { get; } = assignment;

        public CancellationTokenSource CancelSource { get; } = cancelSource;

        public IRunningProcess? Process { get; set; }

        /// <summary>The server has been told how this run ended (so it is not told twice).</summary>
        public bool Reported { get; set; }
    }
}
