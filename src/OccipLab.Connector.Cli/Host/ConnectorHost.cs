using System.Net;
using OccipLab.Connector.Api;
using OccipLab.Connector.Cli.Commands;
using OccipLab.Connector.Config;
using OccipLab.Connector.Doctor;
using OccipLab.Connector.Gpu;
using OccipLab.Connector.Http;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Platform.Ipc;
using OccipLab.Connector.Processes;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Runtime.Native;
using OccipLab.Connector.Security;
using OccipLab.Connector.Storage;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Cli.Host;

/// <summary>
/// What a start was asked for (Q35): the flags of <c>run</c> and where the machine's folders are. <see cref="Development"/>
/// is announced on every start; outside it, an http address, a loopback address and a user-supplied key file are refused.
/// </summary>
public sealed record HostOptions(
    bool AsService,
    bool Development,
    string? ApiUrl,
    string? TrustedKeyFile,
    IPaths? Paths,
    IMachineMetrics? Metrics)
{
    public static HostOptions Default { get; } = new(false, false, null, null, null, null);
}

/// <summary>
/// The composition root (Q35, 04 section 2): builds the machine's pieces and starts them together. The work loop runs the
/// work; the control pipe answers the tray and the command line; the log file records both. Everything is stopped together
/// when the token fires: the loop gets its grace through its own shutdown, the pipe stops listening.
/// </summary>
public sealed class ConnectorHost : IAsyncDisposable
{
    private readonly WorkLoop _loop;
    private readonly HttpClient _http;
    private readonly ILog _log;
    private readonly IPaths _paths;
    private readonly ISecretStore _secrets;
    private readonly IConnectorControl _control;
    private readonly ICallerResolver? _callerResolver;
    private readonly IMachineMetrics _metrics;
    private readonly IDisposable? _downloads;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// Builds the host from its parts. Production uses <see cref="CreateAsync"/>; a test gives it its own loop, control and
    /// log, so the host's start and stop can be checked without a GPU, a network or a service.
    /// </summary>
    public ConnectorHost(
        IPaths paths,
        ISecretStore secrets,
        HttpClient http,
        WorkLoop loop,
        IConnectorControl control,
        ICallerResolver? callerResolver,
        ILog log,
        IMachineMetrics metrics,
        IDisposable? downloads = null)
    {
        _paths = paths;
        _secrets = secrets;
        _http = http;
        _loop = loop;
        _control = control;
        _callerResolver = callerResolver;
        _log = log;
        _metrics = metrics;
        _downloads = downloads;
    }

    /// <summary>
    /// Builds the host from the options, refusing what a start must refuse: outside <c>--dev</c>, an http or loopback API
    /// address and a user-supplied key file. A machine with no release key built in still starts: every bundle verification
    /// will fail with a clear line, and doctor reports it.
    /// </summary>
    public static async Task<ConnectorHost> CreateAsync(HostOptions options, CancellationToken cancellationToken)
    {
        var paths = options.Paths ?? ConnectorPaths.ForThisMachine();
        var configStore = new JsonConfigStore(paths);
        var secrets = SecretStoreFactory.Create(paths);
        var log = new FileLog(paths.Logs);
        var metrics = options.Metrics ?? new MachineMetrics();
        var version = PairCommand.Version();

        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);

        // The API address: the one the machine was paired with, or the one this start was told to use.
        string url;
        if (!string.IsNullOrWhiteSpace(options.ApiUrl))
        {
            url = ApiUrlPolicy.Enforce(options.ApiUrl, options.Development);
        }
        else if (!string.IsNullOrWhiteSpace(config.ApiBaseUrl))
        {
            url = ApiUrlPolicy.Enforce(config.ApiBaseUrl, options.Development);
        }
        else
        {
            url = Defaults.ApiBaseUrl; // unpaired: the loop will idle, and pairing sets the real address
            if (ApiUrlPolicy.MustNotBeUsed(url, options.Development))
            {
                log.Warning(ApiUrlPolicy.NoAddressMessage + " Pairing is refused until a build with an address is installed.");
            }
        }

        // The trusted keys: the built-in ones, or the developer's file with --dev.
        IReadOnlyList<byte[]> keys;
        if (!string.IsNullOrWhiteSpace(options.TrustedKeyFile))
        {
            if (!options.Development)
            {
                throw new HostStartException("a key file is only allowed with --dev");
            }

            keys = TrustedKeys.FromFile(options.TrustedKeyFile);
        }
        else
        {
            keys = TrustedKeys.FromEmbedded();
        }

        if (keys.Count == 0)
        {
            log.Warning("no release key is built into this connector; no bundle can be verified until one is");
        }

        // The HTTP client: the proxy from the config when set, TLS validation untouched, and no overall timeout, because the
        // long poll waits as long as the server's poll window; every request carries its own cancellation.
        var handler = new SocketsHttpHandler
        {
            Proxy = string.IsNullOrWhiteSpace(config.Proxy) ? null : new WebProxy(config.Proxy),
            UseProxy = !string.IsNullOrWhiteSpace(config.Proxy),
        };
        var http = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var clock = new RealClock();
        var address = new ApiAddress(new Uri(url));
        var api = new ConnectorApiClient(address, http, secrets, clock);

        // One cached probe is shared by the loop and the control pipe: a window asking for the status every second must not start nvidia-smi each time.
        var rawProbe = new NvidiaSmiProbe(new ProcessCommandRunner());
        var probe = new CachedGpuProbe(rawProbe, clock);
        var sandbox = new ProcessSandbox();
        var platform = PlatformName();
        IReadOnlyList<string> roles = ["tracking", "training"];
        // The API answers the bundle route, but it does not declare IBundleSource (a gap for the lead): a one-line adapter.
        IBundleSource bundles = new ApiBundleSource(api);
        // Windows: an external training runner (an AppContainer with one capability) may read the unpacked layers and the base weights, and nothing else (#311).
        // Nothing here may stop the connector: without the access the runner fails closed and tracking is unaffected.
        IRunnerAccess? runnerAccess = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                runnerAccess = new RunnerCapability();
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or ArgumentException)
            {
                log.Warning("the runner sandbox is not set up on this machine; external model families will not start");
            }
        }

        var runtime = new NativeWorkloadRuntime(bundles, http, keys, paths, sandbox, platform, roles, config.Proxy, runnerAccess: runnerAccess, cacheMaxGb: config.CacheMaxGb);
        runtime.CleanUpAfterCrash();
        runtime.RunnerAccessFailed = count => log.Warning($"the runner sandbox could not be given read access to {count} folder(s) for a run");
        runtime.CacheOverLimit = (held, limit) => log.Warning($"the layers the connector keeps hold {held >> 20} MB, over the cache limit of {limit >> 20} MB; nothing more can be removed");
        try
        {
            var notGranted = runtime.GrantRunnerAccess();
            if (notGranted > 0)
            {
                log.Warning($"the runner sandbox could not be given read access to {notGranted} folder(s); external model families will not start on this machine");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Warning("the runner sandbox access could not be set at start; external model families will not start on this machine");
        }

        // The download manager: the window starts, pauses and stops downloads through it, and the loop fetches a job's runtime through it too.
        var downloads = new RuntimeDownloads(runtime, clock, paths.Layers, roles: roles, log: log, readyFile: Path.Combine(paths.Data, "ready-runtimes.json"));
        var power = new WindowsPowerRequest();
        var loop = new WorkLoop(api, probe, runtime, new AssignmentValidator(), power, configStore, secrets, version, log, clock)
        {
            Platform = platform,
            FreeRamMb = metrics.FreeRamMb,
            FreeDiskGb = metrics.FreeDiskGb(paths.Data),
            Development = options.Development,
            Downloads = downloads,
        };

        var doctor = new DoctorRunner(
            rawProbe,
            api,
            secrets,
            configStore,
            version,
            FreeSpaceBytes,
            async (role, bundleVersion) =>
            {
                var links = await api.GetBundleAsync(role, platform, cancellationToken).ConfigureAwait(false);
                return links is not null && string.Equals(links.Version, bundleVersion, StringComparison.Ordinal);
            },
            selfTest: null);

        var control = new ControlAdapter(loop, api, configStore, secrets, probe, version, doctor, paths.Logs, address, options.Development, log, clock, downloads);
        downloads.StopRun = attemptId => loop.StopRun(attemptId, force: false);
        var callerResolver = CreateCallerResolver();

        if (options.Development)
        {
            log.Warning("development mode: unsigned bundles and a local API are allowed");
        }

        log.Info($"the connector is starting ({version}, {(options.AsService ? "service" : "foreground")})");
        var host = new ConnectorHost(paths, secrets, http, loop, control, callerResolver, log, metrics, downloads);
        control.StopHost = host.RequestStop;
        return host;
    }

    /// <summary>Ends <see cref="RunAsync"/> as a stop does (the loop gets its grace). The service host leaves once <see cref="RunAsync"/> returns.</summary>
    public void RequestStop()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// Starts everything: the work loop and the control pipe, together. Returns when the token is cancelled (Ctrl+C or a
    /// service stop): the loop has had its grace, the pipe is closed, and the process can leave.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var token = linked.Token;

        // Free RAM and disk are refreshed on a short cadence, so the offer always says what the machine has now.
        var metricsTask = RefreshMetricsAsync(_loop, _metrics, _paths, token);

        // The control pipe is the Windows named pipe (04 section 2a); on Linux the service runs without it for now.
        Task pipeTask = Task.CompletedTask;
        var pipeStarted = false;
        if (OperatingSystem.IsWindows() && _callerResolver is not null)
        {
            pipeStarted = true;
            var pipeServer = new NamedPipeControlServer(Defaults.PipeName, new ControlDispatcher(_control), _callerResolver);
            pipeTask = pipeServer.RunAsync(token);
        }

        var loopTask = SuperviseLoopAsync(token);
        // The loop is supervised for the life of the host: it returns at once while the machine is unpaired and after a revoked
        // credential, and is started again when a credential appears, so pairing through the pipe needs no restart. The host
        // ends when the token fires or the pipe stops.
        try
        {
            // Without a pipe there is nothing to wait on but the stop: a finished placeholder task must not end the host.
            await (pipeStarted ? Task.WhenAny(pipeTask, Task.Delay(Timeout.Infinite, token)) : Task.Delay(Timeout.Infinite, token))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A stop is a normal end.
        }

        _cts.Cancel();
        try
        {
            // The loop first: its last log line is what the user's "stopped" line follows.
            await loopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A stop is a normal end of the loop.
        }

        try
        {
            await pipeTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A stop is a normal end of the pipe.
        }

        await metricsTask.ConfigureAwait(false);
        _log.Info("the connector has stopped");
    }

    private async Task SuperviseLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await _loop.RunAsync(cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // The loop came back without being asked to stop: not paired, or the credential was revoked. Wait for a credential,
            // looking every few seconds, and never spin.
            try
            {
                do
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                }
                while ((await _secrets.LoadCredentialAsync(cancellationToken).ConfigureAwait(false)) is null or { IsEmpty: true });
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task RefreshMetricsAsync(WorkLoop loop, IMachineMetrics metrics, IPaths paths, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            loop.FreeRamMb = metrics.FreeRamMb;
            loop.FreeDiskGb = metrics.FreeDiskGb(paths.Data);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static ICallerResolver CreateCallerResolver()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCallerResolver();
        }

        // Linux has no interactive/administrator split yet: local callers are interactive, nothing else is allowed.
        return new LocalCallerResolver();
    }

    private static Task<long> FreeSpaceBytes(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(folder);
            if (root is null || root.Length == 0)
            {
                return Task.FromResult(0L);
            }

            return Task.FromResult(new DriveInfo(root).AvailableFreeSpace);
        }
        catch (Exception)
        {
            return Task.FromResult(0L);
        }
    }

    internal static string PlatformName() =>
        OperatingSystem.IsWindows()
            ? (Environment.Is64BitOperatingSystem ? "win-x64" : "win-x86")
            : (Environment.Is64BitOperatingSystem ? "linux-x64" : "linux-x86");

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _loop.DisposeAsync().ConfigureAwait(false);
        _downloads?.Dispose();
        _http.Dispose();
        _cts.Dispose();
    }
}

/// <summary>A start that must refuse itself: an address or a key file the connector will not run with.</summary>
public sealed class HostStartException(string message) : Exception(message);

/// <summary>
/// The caller resolver on a machine without the Windows split: a local caller is interactive, and the pipe's own access list
/// is what keeps the rest out.
/// </summary>
internal sealed class LocalCallerResolver : ICallerResolver
{
    public CallerKind Resolve(System.IO.Pipes.NamedPipeServerStream pipe) => CallerKind.Interactive;
}
