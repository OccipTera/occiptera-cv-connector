using System.Text.Json;
using System.Text.Json.Serialization;
using OccipLab.Connector.Api;

namespace OccipLab.Connector.Ipc;

// The contract between the connector service and what runs beside it on the same machine: the tray and the command line (04 section 2a).
// Nothing that crosses it can hold a credential, a run token, a bundle key or a signed link: the types below simply have no field for one.

/// <summary>What the status shows. States are words and never colours alone (04 section 2a).</summary>
public enum ConnectorState
{
    NotPaired,
    Idle,
    Busy,
    Preparing,
    Paused,
    NeedsAttention,
}

/// <summary>
/// One GPU. <see cref="Uuid"/> names it everywhere (the window turns it on or off by it); <see cref="Enabled"/> is false when the user turned it off;
/// <see cref="InUseBy"/> is the kind word of the run holding it.
/// </summary>
public sealed record GpuStatus(
    string Name, int VramMb, int FreeVramMb, string? Driver = null, string? Uuid = null, bool Enabled = true, string? InUseBy = null);

public sealed record CurrentRunStatus(string JobName, string Kind, double ProgressPercent);

public sealed record PreparingStatus(string Role, string Version, int DoneMb, int TotalMb);

public enum RunPhase
{
    Preparing,
    Running,
    Stopping,
}

/// <summary>One run held by this machine. The name and progress come from the server; they are absent for an API that does not send them.</summary>
public sealed record RunStatus(
    string AttemptId,
    string Kind,
    string? JobName,
    double? Percent,
    string? Stage,
    int? CurrentFrame,
    int? TotalFrames,
    RunPhase Phase,
    DateTimeOffset StartedAt);

public enum RuntimePhase
{
    Ready,
    Missing,
    Queued,
    Downloading,
    Paused,
    Verifying,
    Failed,
    Updating,
}

/// <summary>One runtime (a role at a version) and the state of its download.</summary>
public sealed record RuntimeStatus(
    string Role,
    string Version,
    RuntimePhase Phase,
    long DoneBytes,
    long TotalBytes,
    long MissingBytes,
    long BytesPerSecond,
    string? WaitingJobKind,
    string? Problem);

/// <summary>The tray's and the CLI's whole view of the service.</summary>
public sealed record StatusDto(
    ConnectorState State,
    string MachineName,
    string? AccountName,
    bool Paired,
    bool Paused,
    DateTimeOffset? PausedUntil,
    IReadOnlyList<GpuStatus> Gpus,
    CurrentRunStatus? CurrentRun,
    PreparingStatus? Preparing,
    string? Attention,
    string ConnectorVersion,
    string? WebUrl = null,
    IReadOnlyList<RunStatus>? Runs = null,
    IReadOnlyList<RuntimeStatus>? Runtimes = null);

/// <summary>
/// The service refuses a request that was well formed, with a sentence for the person (an unknown run, a GPU that is not here). The dispatcher
/// answers with exactly this text; nothing else an exception says ever crosses the pipe.
/// </summary>
public static class ControlMessages
{
    /// <summary>What the status says once an exit has begun: the service is still there but is going away, so a window must not treat it as running.</summary>
    public const string ShuttingDown = "The connector is shutting down.";
}

public sealed class ControlRefusedException(string message) : Exception(message);

public sealed record CheckResult(string Name, bool Passed, string? Fix);

/// <summary>What the service offers its local clients. The service implements it; the pipe server calls it only after the caller is authorised.</summary>
public interface IConnectorControl
{
    Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Stop taking new work (a running job continues) until <paramref name="until"/>, or until resumed when null.</summary>
    Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken);

    Task ResumeAsync(CancellationToken cancellationToken);

    /// <summary>End the current run as stopped by the user (02 section 5, <c>user_stopped</c>). False when nothing is running.</summary>
    Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken);

    /// <summary>
    /// End one run as stopped by the user. With <paramref name="force"/> the worker's whole process tree is killed at once instead of waiting for its cancel grace.
    /// Refuses (<see cref="ControlRefusedException"/>) a run this service does not hold.
    /// </summary>
    Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken);

    /// <summary>Turn a GPU on or off for this connector. Refuses a GPU that is not on this machine.</summary>
    Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken);

    /// <summary>Start (or queue) the download of a role's runtime.</summary>
    Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken);

    Task RuntimePauseAsync(string role, CancellationToken cancellationToken);

    Task RuntimeResumeAsync(string role, CancellationToken cancellationToken);

    /// <summary>Stop a role's download and delete what it had fetched.</summary>
    Task RuntimeStopAsync(string role, CancellationToken cancellationToken);

    /// <summary>Pair this machine with a code from the web app, at <paramref name="apiBaseUrl"/> when one is given (an unpaired service has none of
    /// its own). The credential is stored by the service; nothing of it comes back.</summary>
    Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken);

    /// <summary>Unlinks this machine: the server is told first (best effort), then the credential and the saved address are removed and the loop is stopped.</summary>
    Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken);

    /// <summary>The folder of the sanitized log (readable by every user of the machine).</summary>
    Task<string> GetLogsFolderAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stop the whole service: running work ends as stopped by the user through the loop's graceful path, then the process exits. The answer goes back
    /// before the stop starts, so the caller is not left waiting on a pipe that is closing.
    /// </summary>
    Task ShutdownAsync(CancellationToken cancellationToken);
}

public sealed record PairOutcome(bool Ok, string? Message, string? AccountName);

/// <summary>What an unpairing did: <paramref name="ServerNotified"/> is false when the server could not be told, and <paramref name="Message"/> then says what the person must do in the web app.</summary>
public sealed record UnpairOutcome(bool ServerNotified, string Message);

/// <summary>Who is calling the pipe, decided by the service from the operating system, never from what the caller says.</summary>
public enum CallerKind
{
    /// <summary>A network logon, a service or anything else: it gets nothing.</summary>
    Other,

    /// <summary>A person signed in at this machine.</summary>
    Interactive,

    /// <summary>A person signed in at this machine who is an elevated administrator.</summary>
    Administrator,
}

/// <summary>The operations on the pipe.</summary>
public static class Operations
{
    public const string Status = "status";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string StopCurrentRun = "stopCurrentRun";
    public const string Pair = "pair";
    public const string Unpair = "unpair";
    public const string RunChecks = "runChecks";
    public const string OpenLogs = "openLogs";
    public const string StopRun = "stopRun";
    public const string SetGpuEnabled = "setGpuEnabled";
    public const string RuntimeDownload = "runtimeDownload";
    public const string RuntimePause = "runtimePause";
    public const string RuntimeResume = "runtimeResume";
    public const string RuntimeStop = "runtimeStop";
    public const string Shutdown = "shutdown";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Status, Pause, Resume, StopCurrentRun, Pair, Unpair, RunChecks, OpenLogs,
        StopRun, SetGpuEnabled, RuntimeDownload, RuntimePause, RuntimeResume, RuntimeStop, Shutdown,
    };
}

/// <summary>Who may do what (04 section 2a). Pure, so every cell of the table is tested.</summary>
public static class PipePolicy
{
    public static bool IsAllowed(string operation, CallerKind caller, bool paired)
    {
        if (caller == CallerKind.Other || !Operations.All.Contains(operation))
        {
            return false;
        }

        return operation switch
        {
            // Pairing is for anyone signed in, but only while the machine belongs to nobody: moving a paired machine to another account, and
            // removing it, need an elevated administrator, so a second person signed in to the same computer cannot take it over.
            Operations.Pair => !paired || caller == CallerKind.Administrator,
            Operations.Unpair => caller == CallerKind.Administrator,
            _ => true,
        };
    }
}

/// <summary>One request or answer per line of JSON.</summary>
public sealed record PipeRequest(string Op, JsonElement? Args);

public sealed record PipeResponse(bool Ok, string? Error, JsonElement? Data);

public static class PipeJson
{
    public static readonly JsonSerializerOptions Options = new(Json.Options)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The longest line the service reads: a request is a few hundred bytes, so anything bigger is refused, not buffered.</summary>
    public const int MaxLineBytes = 16 * 1024;
}
