using OccipLab.Connector.Api;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Platform;

/// <summary>Time, so every wait in the work loop can be driven by a test.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }

    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>The machine's GPUs, named by UUID (02 section 5): nvidia-smi and CUDA number them differently, a UUID is the same everywhere.</summary>
public interface IGpuProbe
{
    Task<IReadOnlyList<GpuInfo>> ProbeAsync(CancellationToken cancellationToken);
}

/// <summary>Where the connector keeps its credential: DPAPI on Windows, a file with tight permissions on Linux. Never config.json.</summary>
public interface ISecretStore
{
    Task SaveCredentialAsync(Secret credential, CancellationToken cancellationToken);

    Task<Secret?> LoadCredentialAsync(CancellationToken cancellationToken);

    Task DeleteCredentialAsync(CancellationToken cancellationToken);
}

/// <summary>The folders the connector uses (04 section 5). Everything under them is created with access limited to the service account.</summary>
public interface IPaths
{
    string Data { get; }

    string Config { get; }

    string Logs { get; }

    string Runs { get; }

    string Layers { get; }

    string RoleCache(string role);

    string RoleModels(string role);
}

/// <summary>
/// Lets a sandboxed external training runner read what it needs and nothing else (Windows, #311): the unpacked runtime layers and the base weights.
/// Both calls are idempotent and never throw; they return false when the access could not be set, so the runner finds nothing readable and fails
/// closed. The code layer, the config, the runs, the caches, the logs and the data root are never offered.
/// </summary>
public interface IRunnerAccess
{
    /// <summary>Read and execute on an unpacked layer folder (inherited by everything in it).</summary>
    bool GrantLayer(string folder);

    /// <summary>Read on a model folder's <c>weights</c> folder, created when missing (inherited by everything in it).</summary>
    bool GrantWeights(string weightsFolder);
}

/// <summary>Keeps the machine awake while a run is active, and says whether it is on battery.</summary>
public interface IPowerRequest
{
    IDisposable HoldSystemAwake(string reason);

    bool OnBattery { get; }
}

/// <summary>
/// What the sandbox starts: a child process with a clean environment, and a secret written to its stdin. When <c>ScratchFolder</c> is set and
/// <c>ScratchLimitBytes</c> is above zero, the sandbox ends the worker if that folder grows past the limit. When <c>FreeSpaceFolder</c> is set
/// and <c>MinFreeBytes</c> is above zero, the sandbox also ends the worker when the free space of that folder's volume falls below the floor
/// and keeps falling.
/// </summary>
public sealed record ProcessSpec(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    Secret StdinLine,
    int MemoryLimitMb,
    TimeSpan WallClockLimit,
    string? ScratchFolder = null,
    long ScratchLimitBytes = 0,
    string? FreeSpaceFolder = null,
    long MinFreeBytes = 0);

/// <summary>How a worker process ended.</summary>
public sealed record ProcessExit(int ExitCode, bool KilledByTimeout, bool OutOfMemory, string OutputTail, bool DiskLimitExceeded = false);

public interface IRunningProcess : IAsyncDisposable
{
    Task<ProcessExit> WaitAsync(CancellationToken cancellationToken);

    /// <summary>Ends the process and everything it started.</summary>
    void KillTree();
}

/// <summary>Starts a worker with limits it cannot lift: a Job Object and a restricted token on Windows; limits and no-new-privileges on Linux.</summary>
public interface IProcessSandbox
{
    IRunningProcess Start(ProcessSpec spec);
}

/// <summary>Runs one assignment's worker from a runtime (the native bundle runtime, later optionally Docker).</summary>
public interface IWorkloadRuntime
{
    /// <summary>The roles this runtime can run.</summary>
    IReadOnlyCollection<string> Roles { get; }

    /// <summary>Makes sure the bundle the server expects is present and verified, downloading what is missing.</summary>
    Task EnsureBundleAsync(string role, string version, IProgress<Preparing>? progress, CancellationToken cancellationToken);

    /// <summary>Starts the worker for an assignment whose bundle is present. The connector never names a workload: it passes the assignment on.</summary>
    Task<IRunningProcess> StartAsync(Assignment assignment, CancellationToken cancellationToken);
}
