using System.Text.Json;
using System.Text.Json.Serialization;
using FoundryConnector.Api;

namespace FoundryConnector.Ipc;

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

public sealed record GpuStatus(string Name, int VramMb, int FreeVramMb, string? Driver = null);

public sealed record CurrentRunStatus(string JobName, string Kind, double ProgressPercent);

public sealed record PreparingStatus(string Role, string Version, int DoneMb, int TotalMb);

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
    string? WebUrl = null);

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

    /// <summary>Pair this machine with a code from the web app, at <paramref name="apiBaseUrl"/> when one is given (an unpaired service has none of
    /// its own). The credential is stored by the service; nothing of it comes back.</summary>
    Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken);

    Task UnpairAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken);

    /// <summary>The folder of the sanitized log (readable by every user of the machine).</summary>
    Task<string> GetLogsFolderAsync(CancellationToken cancellationToken);
}

public sealed record PairOutcome(bool Ok, string? Message, string? AccountName);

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

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Status, Pause, Resume, StopCurrentRun, Pair, Unpair, RunChecks, OpenLogs,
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
