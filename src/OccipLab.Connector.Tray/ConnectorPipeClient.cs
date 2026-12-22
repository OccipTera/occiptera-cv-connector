using System.Text.Json;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform.Ipc;

namespace OccipLab.Connector.Tray;

/// <summary>
/// The tray's end of the service's local control pipe (04 section 2a): one method per operation. The tray holds no secret of its
/// own; everything it knows about the machine comes through here, and the pipe's types have no field for a credential, a run token
/// or a signed link. The view models and the tests use a fake of this interface.
/// </summary>
public interface IConnectorPipeClient
{
    Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Stop taking new work until <paramref name="until"/>, or until resumed when null.</summary>
    Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken);

    Task ResumeAsync(CancellationToken cancellationToken);

    /// <summary>End the current run as stopped by the user. False when nothing is running.</summary>
    Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken);

    /// <summary>End one run as stopped by the user; with <paramref name="force"/> its process tree is ended at once. False when nothing was stopped.</summary>
    Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken);

    /// <summary>Turn a GPU (by its UUID) on or off for OccipLab jobs.</summary>
    Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken);

    /// <summary>Start, or queue, the download of a role's runtime.</summary>
    Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken);

    Task RuntimePauseAsync(string role, CancellationToken cancellationToken);

    Task RuntimeResumeAsync(string role, CancellationToken cancellationToken);

    /// <summary>Stop a role's download and delete what it had fetched.</summary>
    Task RuntimeStopAsync(string role, CancellationToken cancellationToken);

    /// <summary>Pair this machine with a code from the web app. The credential is stored by the service; nothing of it comes back.</summary>
    Task<PairOutcome> PairAsync(string code, string machineName, CancellationToken cancellationToken);

    Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken);

    /// <summary>The folder of the sanitized log (readable by every user of the machine).</summary>
    Task<string> GetLogsFolderAsync(CancellationToken cancellationToken);

    /// <summary>Stop the whole service (the tray's Exit). Running work ends as stopped by the user; the service answers first, then stops.</summary>
    Task ShutdownAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The named-pipe implementation: one request, one answer, a 10-second patience, the same shape the command line uses. A pipe that
/// is not there is not an error of the tray: the service is simply not running, and the tray says so in words.
/// </summary>
public sealed class ConnectorPipeClient : IConnectorPipeClient
{
    /// <summary>How long the tray waits for the service's answer before it says the service is not running.</summary>
    public static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string, CancellationToken, Task<string>> _send;

    public ConnectorPipeClient(string? pipeName = null)
    {
        var name = pipeName ?? NamedPipeControlServer.DefaultName;
        _send = (line, cancellationToken) => SendOverPipeAsync(name, line, cancellationToken);
    }

    /// <summary>A client over another transport (one request line in, one answer line out): the tests wire it straight to the service's dispatcher.</summary>
    public ConnectorPipeClient(Func<string, CancellationToken, Task<string>> send)
    {
        _send = send;
    }

    public async Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var data = Require(await CallAsync(Operations.Status, null, cancellationToken).ConfigureAwait(false));
        return data.Deserialize<StatusDto>(PipeJson.Options)
            ?? throw new PipeCallFailedException("The service's answer is not understood.");
    }

    public Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken) =>
        CallAsync(Operations.Pause, new { until }, cancellationToken);

    public Task ResumeAsync(CancellationToken cancellationToken) =>
        CallAsync(Operations.Resume, null, cancellationToken);

    public async Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken)
    {
        var data = await CallAsync(Operations.StopCurrentRun, null, cancellationToken).ConfigureAwait(false);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("stopped", out var stopped) && stopped.GetBoolean();
    }

    public async Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken)
    {
        var data = await CallAsync(Operations.StopRun, new { attemptId, force }, cancellationToken).ConfigureAwait(false);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("stopped", out var stopped) && stopped.GetBoolean();
    }

    public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken) =>
        CallAsync(Operations.SetGpuEnabled, new { uuid, enabled }, cancellationToken);

    public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) =>
        CallAsync(Operations.RuntimeDownload, new { role }, cancellationToken);

    public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) =>
        CallAsync(Operations.RuntimePause, new { role }, cancellationToken);

    public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) =>
        CallAsync(Operations.RuntimeResume, new { role }, cancellationToken);

    public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) =>
        CallAsync(Operations.RuntimeStop, new { role }, cancellationToken);

    public async Task<PairOutcome> PairAsync(string code, string machineName, CancellationToken cancellationToken)
    {
        var data = Require(await CallAsync(Operations.Pair, new { code, name = machineName }, cancellationToken).ConfigureAwait(false));
        return data.Deserialize<PairOutcome>(PipeJson.Options)
            ?? throw new PipeCallFailedException("The service's answer is not understood.");
    }

    public async Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken)
    {
        var data = Require(await CallAsync(Operations.RunChecks, null, cancellationToken).ConfigureAwait(false));
        return data.Deserialize<IReadOnlyList<CheckResult>>(PipeJson.Options)
            ?? throw new PipeCallFailedException("The service's answer is not understood.");
    }

    public async Task<string> GetLogsFolderAsync(CancellationToken cancellationToken)
    {
        var data = await CallAsync(Operations.OpenLogs, null, cancellationToken).ConfigureAwait(false);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("folder", out var folder) && folder.ValueKind == JsonValueKind.String
            ? folder.GetString() ?? string.Empty
            : throw new PipeCallFailedException("The service's answer is not understood.");
    }

    public Task ShutdownAsync(CancellationToken cancellationToken) =>
        CallAsync(Operations.Shutdown, null, cancellationToken);

    /// <summary>The data of an operation that must answer with some: an empty answer is not understood.</summary>
    private static JsonElement Require(JsonElement data) =>
        data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? throw new PipeCallFailedException("The service's answer is not understood.")
            : data;

    private static async Task<string> SendOverPipeAsync(string pipeName, string line, CancellationToken cancellationToken)
    {
        try
        {
            return await NamedPipeControlClient.CallAsync(pipeName, line, PipeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or
                                   InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No pipe, a pipe nobody answers, or a timeout: to the user it is one thing, the service is not running.
            throw new ServiceNotRunningException();
        }
    }

    /// <summary>
    /// One request, one answer. The answer's data is null for the operations that do not return anything (pause, resume); the
    /// caller decides what its own operation's data must be.
    /// </summary>
    private async Task<JsonElement> CallAsync(string op, object? args, CancellationToken cancellationToken)
    {
        var line = JsonSerializer.Serialize(new { op, args }, PipeJson.Options);
        var answerLine = await _send(line, cancellationToken).ConfigureAwait(false);

        try
        {
            var response = JsonSerializer.Deserialize<PipeResponse>(answerLine, PipeJson.Options);
            if (response is null || !response.Ok)
            {
                throw new PipeCallFailedException(response?.Error ?? "The service's answer is not understood.");
            }

            // An operation with nothing to say (pause, resume, the runtime operations) answers data null: that is a success, not a misreading.
            return response.Data ?? default;
        }
        catch (JsonException)
        {
            throw new PipeCallFailedException("The service's answer is not understood.");
        }
    }
}

/// <summary>The service is not running: the pipe is not there. The tray says so in words; it is not a failure of the tray.</summary>
public sealed class ServiceNotRunningException : Exception
{
    public ServiceNotRunningException()
        : base("The connector service is not running. Start it with `occiplab-connector run`, or install it with `occiplab-connector install`.")
    {
    }
}

/// <summary>The service answered, and the answer was a refusal or a failure, in words.</summary>
public sealed class PipeCallFailedException(string message) : Exception(message);
