using System.Globalization;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Runtime.Native;

/// <summary>
/// The download manager of the connector window (design 25 sections 3 and 4.6): one entry per runtime (a role at the version the server expects),
/// up to <see cref="MaxConcurrent"/> downloads at a time with the others queued, pause that keeps the parts, resume from the checkpoint, and stop that deletes what is not needed
/// by another download. The work loop's own download of a runtime goes through <see cref="EnsureForRunAsync"/>, so it shows in the window and a
/// download the user started is the one a job joins.
/// <para>
/// Only plain .NET types (<see cref="DriveInfo"/> for free space), so the Linux service uses it unchanged.
/// </para>
/// </summary>
public sealed class RuntimeDownloads : IRuntimeDownloads, IDisposable
{
    /// <summary>Free space that must stay after a download: it is refused unless the drive holds twice what is missing plus this.</summary>
    public const long ReserveBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>The speed shown is the average over this long.</summary>
    public static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(5);

    /// <summary>How many runtimes download at once: the machine has two roles (tracking and training), so each can fetch at the same time. A third waits for a free place.</summary>
    public const int MaxConcurrent = 2;

    /// <summary>A client asking for the status looks at the runtimes again at most this often.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(5);

    public const string UnknownRuntime = "That runtime is not offered for this computer.";

    public const string AlreadyHere = "That runtime is already on this computer.";

    public const string JobWaiting = "A job is waiting for this download, so it cannot be paused.";

    public const string NotDownloading = "That runtime is not being downloaded.";

    public const string CouldNotCheck = "The OccipLab server could not be reached to look at that runtime. Check the connection, then try again.";

    private const long Gigabyte = 1024L * 1024 * 1024;

    private readonly IRuntimeBundles _bundles;
    private readonly IClock _clock;
    private readonly string _layersRoot;
    private readonly Func<string, long> _freeSpace;
    private readonly HashSet<string>? _roles;
    private readonly ILog? _log;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<Task> _checks = [];
    private long _sequence;
    private readonly List<Entry> _running = [];
    private readonly int _maxConcurrent;
    private readonly string? _readyFile;
    private readonly Dictionary<string, string> _lastReady;
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;

    /// <param name="bundles">The native runtime: manifests, layers and their parts.</param>
    /// <param name="clock">The clock the speed is measured on.</param>
    /// <param name="layersRoot">The folder of the layer store; free space is read from its drive.</param>
    /// <param name="freeSpace">Free bytes on the drive of a folder; <see cref="DriveInfo"/> when null.</param>
    /// <param name="roles">The roles this machine runs; a role the server names that is not among them is ignored. All roles when null.</param>
    /// <param name="log">The connector's log, for why a download failed (never a link or a key).</param>
    /// <param name="maxConcurrent">How many downloads run at once; <see cref="MaxConcurrent"/> by default (one in a test of the queue).</param>
    /// <param name="readyFile">A small file that remembers, per role, the last version that became ready (role and version only), so a newer version after a restart is an update. None when null.</param>
    public RuntimeDownloads(
        IRuntimeBundles bundles, IClock clock, string layersRoot, Func<string, long>? freeSpace = null,
        IEnumerable<string>? roles = null, ILog? log = null, string? readyFile = null, int maxConcurrent = MaxConcurrent)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrent, 1);
        _maxConcurrent = maxConcurrent;
        ArgumentNullException.ThrowIfNull(bundles);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(layersRoot);
        _bundles = bundles;
        _clock = clock;
        _layersRoot = layersRoot;
        _freeSpace = freeSpace ?? FreeBytesOnDriveOf;
        _roles = roles is null ? null : new HashSet<string>(roles, StringComparer.Ordinal);
        _log = log;
        _readyFile = readyFile;
        _lastReady = LoadReady(readyFile);
    }

    /// <summary>
    /// Ends the run waiting for a download when the user stops the download (<c>StopRun(attemptId)</c> of the work loop, without force). Set by the host
    /// once the loop exists; without it a stop still cancels the download, and the waiting run ends with it.
    /// </summary>
    public Func<string, bool>? StopRun { get; set; }

    private DateTimeOffset Now => _clock.UtcNow;

    public IReadOnlyList<RuntimeStatus> GetStatuses()
    {
        lock (_gate)
        {
            var now = Now;
            return _entries.Values.OrderBy(e => e.Role, StringComparer.Ordinal).Select(e => StatusOf(e, now)).ToList();
        }
    }

    public PreparingStatus? GetActivePreparing()
    {
        lock (_gate)
        {
            // The download a job waits for is the one the heartbeat reports; with none waited for, the one that has been running longest.
            var active = _running
                .Where(e => e.Phase == RuntimePhase.Downloading)
                .OrderByDescending(e => e.Waiters.Count > 0)
                .ThenBy(e => e.QueueOrder)
                .FirstOrDefault();
            return active is null ? null : PreparingOf(active);
        }
    }

    public PreparingStatus? GetProgress(string role)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(role, out var entry) && entry.Phase == RuntimePhase.Downloading ? PreparingOf(entry) : null;
        }
    }

    public void Expect(IReadOnlyDictionary<string, string> bundles)
    {
        ArgumentNullException.ThrowIfNull(bundles);
        var toCheck = new List<Entry>();
        lock (_gate)
        {
            foreach (var (role, version) in bundles)
            {
                if ((_roles is not null && !_roles.Contains(role)) || string.IsNullOrEmpty(version))
                {
                    continue;
                }

                if (!_entries.TryGetValue(role, out var entry))
                {
                    entry = NewEntry(role, version);
                    _entries[role] = entry;
                    toCheck.Add(entry);
                }
                else if (!string.Equals(entry.Version, version, StringComparison.Ordinal))
                {
                    if (IsBusy(entry))
                    {
                        entry.PendingVersion = version; // switched when the running download ends
                    }
                    else
                    {
                        SwitchVersion(entry, version);
                        toCheck.Add(entry);
                    }
                }
                else if (!entry.Checked && entry.Checking == 0 && !IsBusy(entry) && entry.Phase != RuntimePhase.Paused)
                {
                    toCheck.Add(entry); // an earlier check could not reach the server: try again with this heartbeat
                }
            }
        }

        foreach (var entry in toCheck)
        {
            CheckInBackground(entry);
        }
    }

    public void RefreshIfStale()
    {
        var toCheck = new List<Entry>();
        lock (_gate)
        {
            var now = Now;
            if (now - _lastRefresh < RefreshEvery)
            {
                return;
            }

            _lastRefresh = now;
            toCheck.AddRange(_entries.Values.Where(e => !IsBusy(e) && e.Phase != RuntimePhase.Paused && e.Checking == 0));
        }

        foreach (var entry in toCheck)
        {
            CheckInBackground(entry);
        }
    }

    /// <summary>Completes when the checks started so far have ended (start-up, a changed version, a refresh). For a clean shutdown and for tests.</summary>
    public Task WaitForChecksAsync()
    {
        Task[] running;
        lock (_gate)
        {
            _checks.RemoveAll(t => t.IsCompleted);
            running = _checks.ToArray();
        }

        return Task.WhenAll(running);
    }

    public async Task DownloadAsync(string role, CancellationToken cancellationToken)
    {
        var entry = Require(role);
        await EnsureCheckedAsync(entry, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (!entry.Checked)
            {
                throw new ControlRefusedException(CouldNotCheck);
            }

            switch (entry.Phase)
            {
                case RuntimePhase.Ready:
                    throw new ControlRefusedException(AlreadyHere);
                case RuntimePhase.Queued or RuntimePhase.Downloading:
                    return;
                default:
                    RefuseIfNoSpace(entry);
                    Enqueue(entry);
                    Pump();
                    return;
            }
        }
    }

    public Task ResumeAsync(string role, CancellationToken cancellationToken) => DownloadAsync(role, cancellationToken);

    public async Task PauseAsync(string role, CancellationToken cancellationToken)
    {
        Task? running = null;
        lock (_gate)
        {
            var entry = Require(role);
            if (entry.Waiters.Count > 0)
            {
                throw new ControlRefusedException(JobWaiting);
            }

            switch (entry.Phase)
            {
                case RuntimePhase.Downloading:
                    entry.Intent = Intent.Pause;
                    entry.Cts?.Cancel();
                    running = entry.Running;
                    break;
                case RuntimePhase.Queued:
                    entry.Phase = RuntimePhase.Paused;
                    break;
                case RuntimePhase.Paused:
                    break;
                default:
                    throw new ControlRefusedException(NotDownloading);
            }
        }

        if (running is not null)
        {
            await running.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(string role, CancellationToken cancellationToken)
    {
        // The runs waiting for this download end as the user's stop first, so what they see is a stop and not a failed download. A job that joins
        // while that goes on is stopped too: the download is cancelled only in a pass that finds no waiter that has not been stopped.
        var stoppedRuns = new HashSet<string>(StringComparer.Ordinal);
        Entry target;
        Task? running = null;
        var first = true;
        while (true)
        {
            List<string> fresh;
            lock (_gate)
            {
                target = Require(role);
                if (first && target.Phase == RuntimePhase.Ready)
                {
                    throw new ControlRefusedException(AlreadyHere);
                }

                first = false;
                fresh = target.Waiters.Keys.Where(stoppedRuns.Add).ToList();
                if (fresh.Count == 0)
                {
                    target.Intent = Intent.Stop;
                    if (target.Phase == RuntimePhase.Downloading)
                    {
                        target.Cts?.Cancel();
                        running = target.Running;
                    }
                    else if (target.Phase != RuntimePhase.Ready)
                    {
                        target.Phase = RuntimePhase.Missing;
                        target.Cycle?.TrySetCanceled(CancellationToken.None);
                        target.Cycle = null;
                    }

                    break;
                }
            }

            foreach (var attemptId in fresh)
            {
                StopRun?.Invoke(attemptId);
            }
        }

        if (running is not null)
        {
            await running.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        string[] unfinished;
        lock (_gate)
        {
            // What another runtime's download (queued, running, paused or failed and waiting for a retry) still needs is not this one's to delete.
            var needed = _entries.Values
                .Where(e => !ReferenceEquals(e, target) && e.Phase is RuntimePhase.Queued or RuntimePhase.Downloading or RuntimePhase.Paused or RuntimePhase.Failed)
                .SelectMany(e => e.Layers.Where(l => !l.Present).Select(l => l.Sha256))
                .ToHashSet(StringComparer.Ordinal);
            unfinished = target.Layers.Where(l => !l.Present && !needed.Contains(l.Sha256)).Select(l => l.Sha256).ToArray();
            target.Intent = Intent.None;
        }

        _bundles.DeleteUnfinished(unfinished);

        lock (_gate)
        {
            target.Phase = RuntimePhase.Missing;
            target.Done = 0;
            target.Problem = null;
            target.IsUpdate = false;
            target.Checked = false;
            target.Samples.Clear();
        }

        try
        {
            await CheckAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Shut down meanwhile: nothing more to do.
        }
    }

    public async Task EnsureForRunAsync(string role, string version, string attemptId, string? jobKind, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(role);
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentException.ThrowIfNullOrEmpty(attemptId);

        Entry entry;
        while (true)
        {
            Task? busy = null;
            lock (_gate)
            {
                if (!_entries.TryGetValue(role, out entry!))
                {
                    entry = NewEntry(role, version);
                    _entries[role] = entry;
                }
                else if (!string.Equals(entry.Version, version, StringComparison.Ordinal))
                {
                    if (IsBusy(entry))
                    {
                        busy = entry.Running; // another version is downloading: it ends first
                    }
                    else
                    {
                        SwitchVersion(entry, version);
                    }
                }
            }

            if (busy is null)
            {
                break;
            }

            await busy.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await EnsureCheckedAsync(entry, cancellationToken).ConfigureAwait(false);

        Task? wait = null; // null: the runtime is here, and only the native runtime has to make its bundle ready for the start
        lock (_gate)
        {
            entry.Waiters[attemptId] = jobKind;
            switch (entry.Phase)
            {
                case RuntimePhase.Ready:
                    break;
                case RuntimePhase.Queued or RuntimePhase.Downloading:
                    wait = JoinCycle(entry, cancellationToken);
                    break;
                default:
                    try
                    {
                        RefuseIfNoSpace(entry);
                    }
                    catch (ControlRefusedException refused)
                    {
                        entry.Waiters.Remove(attemptId);
                        entry.Phase = RuntimePhase.Failed;
                        entry.Problem = refused.Message;
                        throw new IOException(refused.Message);
                    }

                    Enqueue(entry);
                    wait = JoinCycle(entry, cancellationToken);
                    Pump();
                    break;
            }
        }

        try
        {
            await (wait ?? _bundles.FetchAsync(role, version, null, cancellationToken)).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                entry.Waiters.Remove(attemptId);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        Task[] running;
        lock (_gate)
        {
            running = _entries.Values.Select(e => e.Running).OfType<Task>().ToArray();
        }

        try
        {
            Task.WaitAll(running.Concat(_checks.ToArray()).ToArray(), TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // A download that failed while shutting down has nothing left to say.
        }

        _shutdown.Dispose();
    }

    /// <summary>A new entry; when the machine last had this role ready at another version, the new one is an update of a runtime that was here.</summary>
    private Entry NewEntry(string role, string version) =>
        new(role, version) { HadOlder = _lastReady.TryGetValue(role, out var ready) && !string.Equals(ready, version, StringComparison.Ordinal) };

    /// <summary>Records that a role is ready at its entry's version. Called with the gate held; a file that cannot be written costs only the update-after-restart.</summary>
    private void RememberReady(Entry entry)
    {
        if (_readyFile is null || (_lastReady.TryGetValue(entry.Role, out var known) && string.Equals(known, entry.Version, StringComparison.Ordinal)))
        {
            return;
        }

        _lastReady[entry.Role] = entry.Version;
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(_readyFile));
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var temp = _readyFile + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(_lastReady));
            File.Move(temp, _readyFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Warning("the list of ready runtimes could not be saved; a newer version after a restart will wait for the person");
        }
    }

    private static Dictionary<string, string> LoadReady(string? file)
    {
        var ready = new Dictionary<string, string>(StringComparer.Ordinal);
        if (file is null)
        {
            return ready;
        }

        try
        {
            var stored = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
            foreach (var (role, version) in stored ?? [])
            {
                if (!string.IsNullOrEmpty(role) && !string.IsNullOrEmpty(version))
                {
                    ready[role] = version;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Missing or damaged: nothing is remembered.
        }

        return ready;
    }

    private static Task JoinCycle(Entry entry, CancellationToken cancellationToken)
    {
        entry.Cycle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return entry.Cycle.Task.WaitAsync(cancellationToken);
    }

    private Entry Require(string role)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(role, out var entry) ? entry : throw new ControlRefusedException(UnknownRuntime);
        }
    }

    private static bool IsBusy(Entry entry) => entry.Phase is RuntimePhase.Queued or RuntimePhase.Downloading;

    /// <summary>The server now expects another version: what was known of the old one is dropped, and a role that was ready is remembered as one to update.</summary>
    private static void SwitchVersion(Entry entry, string version)
    {
        entry.HadOlder = entry.Phase == RuntimePhase.Ready;
        entry.Version = version;
        entry.PendingVersion = null;
        entry.Phase = RuntimePhase.Missing;
        entry.Done = 0;
        entry.Total = 0;
        entry.Problem = null;
        entry.IsUpdate = false;
        entry.Layers = [];
        entry.Checked = false;
        entry.Samples.Clear();
    }

    private void Enqueue(Entry entry)
    {
        entry.Phase = RuntimePhase.Queued;
        entry.Problem = null;
        entry.QueueOrder = ++_sequence;
    }

    /// <summary>Starts queued downloads while there is a free place. A role a job waits for goes first. Called with the gate held.</summary>
    private void Pump()
    {
        while (_running.Count < _maxConcurrent && !_shutdown.IsCancellationRequested && StartNext())
        {
        }
    }

    private bool StartNext()
    {
        var next = _entries.Values
            .Where(e => e.Phase == RuntimePhase.Queued)
            .OrderByDescending(e => e.Waiters.Count > 0)
            .ThenBy(e => e.QueueOrder)
            .FirstOrDefault();
        if (next is null)
        {
            return false;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        next.Cts = cts;
        next.Intent = Intent.None;
        next.Phase = RuntimePhase.Downloading;
        next.Problem = null;
        next.Samples.Clear();
        next.Samples.Add((Now, next.Done));
        _running.Add(next);
        next.Running = Task.Run(() => RunAsync(next, cts));
        return true;
    }

    private async Task RunAsync(Entry entry, CancellationTokenSource cts)
    {
        string role, version;
        lock (_gate)
        {
            role = entry.Role;
            version = entry.Version;
        }

        var token = cts.Token;
        Exception? failure = null;
        var finished = false;
        try
        {
            await _bundles.FetchAsync(role, version, new SyncProgress(p => OnProgress(entry, p)), token).ConfigureAwait(false);
            finished = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Paused, stopped or shut down: decided below by what was asked.
        }
        catch (Exception ex)
        {
            failure = ex;
            _log?.Warning($"the download of the {role} runtime did not finish: {Cause(ex)}");
        }

        lock (_gate)
        {
            var cycle = entry.Cycle;
            if (finished)
            {
                entry.Phase = RuntimePhase.Ready;
                RememberReady(entry);
                entry.Done = entry.Total;
                entry.Problem = null;
                entry.IsUpdate = false;
                entry.HadOlder = false;
                entry.Layers = entry.Layers.Select(l => l with { Present = true, PartialBytes = 0 }).ToList();
                entry.Cycle = null;
                cycle?.TrySetResult();
            }
            else if (failure is not null)
            {
                entry.Phase = RuntimePhase.Failed;
                entry.Problem = Describe(failure);
                entry.IsUpdate = false;
                entry.HadOlder = false;
                entry.Cycle = null;
                cycle?.TrySetException(failure);
            }
            else if (entry.Intent != Intent.Stop && entry.Waiters.Count > 0 && !_shutdown.IsCancellationRequested)
            {
                // A job joined while the download was being paused: it carries on.
                Enqueue(entry);
            }
            else
            {
                entry.Phase = entry.Intent == Intent.Stop ? RuntimePhase.Missing : RuntimePhase.Paused;
                entry.Cycle = null;
                cycle?.TrySetCanceled(CancellationToken.None);
            }

            entry.Cts = null;
            _running.Remove(entry);
            if (entry.PendingVersion is { } pending && !IsBusy(entry))
            {
                SwitchVersion(entry, pending);
                CheckInBackground(entry);
            }

            Pump();
        }

        cts.Dispose();
    }

    private void OnProgress(Entry entry, BundleProgress progress)
    {
        lock (_gate)
        {
            entry.Done = progress.DoneBytes;
            entry.Total = progress.TotalBytes;
            var now = Now;
            entry.Samples.Add((now, progress.DoneBytes));
            // Keep one sample at or before the window's start, as the baseline of the average, and drop the older ones.
            while (entry.Samples.Count > 2 && entry.Samples[1].At <= now - SpeedWindow)
            {
                entry.Samples.RemoveAt(0);
            }
        }
    }

    private void CheckInBackground(Entry entry)
    {
        var check = Task.Run(async () =>
        {
            try
            {
                await CheckAsync(entry, _shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
        });
        lock (_gate)
        {
            _checks.RemoveAll(t => t.IsCompleted);
            _checks.Add(check);
        }
    }

    private async Task EnsureCheckedAsync(Entry entry, CancellationToken cancellationToken)
    {
        bool checkedAlready;
        lock (_gate)
        {
            checkedAlready = entry.Checked;
        }

        if (!checkedAlready)
        {
            await CheckAsync(entry, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Looks at a runtime without downloading it (see <see cref="CheckCoreAsync"/>); marks the entry as being checked and the time of the last check.</summary>
    private async Task CheckAsync(Entry entry, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            entry.Checking++;
        }

        try
        {
            await CheckCoreAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                entry.Checking--;
                _lastRefresh = Now;
            }
        }
    }

    /// <summary>Looks at a runtime without downloading it: the manifest is verified once (from the server), the layers are looked for on disk.</summary>
    private async Task CheckCoreAsync(Entry entry, CancellationToken cancellationToken)
    {
        string version;
        lock (_gate)
        {
            version = entry.Version;
        }

        BundlePresence? presence = null;
        Exception? error = null;
        try
        {
            presence = await _bundles.GetPresenceAsync(entry.Role, version, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex;
            _log?.Warning($"the {entry.Role} runtime could not be checked: {Cause(ex)}");
        }

        lock (_gate)
        {
            if (!string.Equals(entry.Version, version, StringComparison.Ordinal))
            {
                return; // the server named another version meanwhile; that one has its own check
            }

            if (presence is null)
            {
                if (!IsBusy(entry) && entry.Phase != RuntimePhase.Ready)
                {
                    entry.Problem = error is BundleInvalidException
                        ? "The runtime did not pass its safety check. It was not used."
                        : "The runtime could not be looked at. Check the connection to the OccipLab server.";
                }

                return;
            }

            entry.Checked = true;
            entry.Layers = presence.Layers;
            if (IsBusy(entry))
            {
                return; // the download knows better
            }

            if (presence.IsReady)
            {
                if (entry.Phase != RuntimePhase.Ready)
                {
                    entry.Done = 0;
                    entry.Total = 0;
                }

                entry.Phase = RuntimePhase.Ready;
                RememberReady(entry);
                entry.Problem = null;
                entry.IsUpdate = false;
                entry.HadOlder = false;
                return;
            }

            entry.Total = presence.TotalMissingBytes;
            entry.Done = presence.PartialBytes;
            if (entry.Phase is RuntimePhase.Missing or RuntimePhase.Ready)
            {
                entry.Phase = RuntimePhase.Missing;
                entry.Problem = null;
            }

            // A newer version of a runtime that was here is fetched without being asked (a role never downloaded is never started by itself).
            if (entry.Phase == RuntimePhase.Missing && entry.HadOlder)
            {
                entry.HadOlder = false;
                try
                {
                    RefuseIfNoSpace(entry);
                    entry.IsUpdate = true;
                    Enqueue(entry);
                    Pump();
                }
                catch (ControlRefusedException refused)
                {
                    entry.Phase = RuntimePhase.Failed;
                    entry.Problem = refused.Message;
                }
            }
        }
    }

    private void RefuseIfNoSpace(Entry entry)
    {
        // What the other downloads that are running still need is not free either.
        var remaining = Math.Max(0, entry.Total - entry.Done)
            + _entries.Values.Where(e => !ReferenceEquals(e, entry) && e.Phase == RuntimePhase.Downloading).Sum(e => Math.Max(0, e.Total - e.Done));
        var needed = remaining * 2 + ReserveBytes;
        if (_freeSpace(_layersRoot) < needed)
        {
            var gigabytes = (needed + Gigabyte - 1) / Gigabyte;
            throw new ControlRefusedException(
                string.Create(CultureInfo.InvariantCulture, $"Not enough disk space: about {gigabytes} GB free is needed."));
        }
    }

    private static long FreeBytesOnDriveOf(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            return string.IsNullOrEmpty(root) ? long.MaxValue : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return long.MaxValue; // the drive cannot be read: the download is tried and fails by itself if the disk is full
        }
    }

    private static RuntimeStatus StatusOf(Entry entry, DateTimeOffset now)
    {
        var verifying = entry.Phase == RuntimePhase.Downloading && entry.Total > 0 && entry.Done >= entry.Total;
        var phase = verifying
            ? RuntimePhase.Verifying
            : entry.IsUpdate && entry.Phase is RuntimePhase.Queued or RuntimePhase.Downloading ? RuntimePhase.Updating : entry.Phase;
        return new RuntimeStatus(
            entry.Role,
            entry.Version,
            phase,
            entry.Done,
            entry.Total,
            entry.Phase == RuntimePhase.Ready ? 0 : Math.Max(0, entry.Total - entry.Done),
            entry.Phase == RuntimePhase.Downloading ? SpeedOf(entry, now) : 0,
            entry.Waiters.Count > 0 ? entry.Waiters.Values.FirstOrDefault(kind => !string.IsNullOrEmpty(kind)) : null,
            entry.Problem);
    }

    private static PreparingStatus PreparingOf(Entry entry) =>
        new(entry.Role, entry.Version, (int)Math.Min(int.MaxValue, entry.Done >> 20), (int)Math.Min(int.MaxValue, entry.Total >> 20));

    /// <summary>Bytes per second over the last <see cref="SpeedWindow"/> (or since the start when it is shorter), on the injected clock.</summary>
    private static long SpeedOf(Entry entry, DateTimeOffset now)
    {
        if (entry.Samples.Count == 0)
        {
            return 0;
        }

        var cutoff = now - SpeedWindow;
        var baseline = entry.Samples[0];
        foreach (var sample in entry.Samples)
        {
            if (sample.At > cutoff)
            {
                break;
            }

            baseline = sample;
        }

        var seconds = (now - baseline.At).TotalSeconds;
        return seconds <= 0 ? 0 : (long)Math.Max(0, (entry.Samples[^1].Done - baseline.Done) / seconds);
    }

    /// <summary>A sentence for the window: what failed, never a link, a key or a path.</summary>
    internal static string Describe(Exception exception) => exception switch
    {
        BundleInvalidException => "The runtime did not pass its safety check, so it was discarded. Try the download again.",
        ConnectorApiException { Revoked: true } => "This computer is no longer paired with the OccipLab server. Pair it again, then try the download.",
        ConnectorApiException => "The OccipLab server did not answer the request for the download. Check the connection, then try again.",
        UnauthorizedAccessException => "The connector cannot write to its download folder. Check that the folder is not locked, then try again.",
        RuntimeNotAvailableException => "The OccipLab server has no download for this runtime yet. Try again later.",
        OperationCanceledException => "The download was interrupted. Try again.",
        HttpRequestException or IOException => "The download was interrupted. Check the connection, then try again.",
        _ => $"The download did not finish ({exception.GetType().Name}). Try again.",
    };

    /// <summary>What goes in the log for a failure: the kind of exception, its status when it has one, and its message with links and keys removed.</summary>
    private static string Cause(Exception ex)
    {
        var kind = ex.GetType().Name;
        if (ex is ConnectorApiException api)
        {
            kind += $" (status {api.StatusCode}, code {LogSanitizer.Redact(api.Code)})";
        }

        if (ex is IOException or UnauthorizedAccessException)
        {
            // These messages carry the path of the file, which the log does not keep.
            return $"{kind} (error code 0x{ex.HResult:X8})";
        }

        var inner = ex.InnerException is null ? string.Empty : $"; caused by {ex.InnerException.GetType().Name}";
        return $"{kind}: {LogSanitizer.Redact(ex.Message)}{inner}";
    }

    private enum Intent
    {
        None,
        Pause,
        Stop,
    }

    private sealed class Entry(string role, string version)
    {
        public string Role { get; } = role;

        public string Version { get; set; } = version;

        public string? PendingVersion { get; set; }

        public RuntimePhase Phase { get; set; } = RuntimePhase.Missing;

        public long Done { get; set; }

        public long Total { get; set; }

        public string? Problem { get; set; }

        public bool Checked { get; set; }

        public int Checking { get; set; }

        public bool IsUpdate { get; set; }

        public bool HadOlder { get; set; }

        public IReadOnlyList<LayerPresence> Layers { get; set; } = [];

        public Dictionary<string, string?> Waiters { get; } = new(StringComparer.Ordinal);

        public Intent Intent { get; set; }

        public long QueueOrder { get; set; }

        public CancellationTokenSource? Cts { get; set; }

        public Task? Running { get; set; }

        public TaskCompletionSource? Cycle { get; set; }

        public List<(DateTimeOffset At, long Done)> Samples { get; } = [];
    }

    private sealed class SyncProgress(Action<BundleProgress> report) : IProgress<BundleProgress>
    {
        public void Report(BundleProgress value) => report(value);
    }
}
