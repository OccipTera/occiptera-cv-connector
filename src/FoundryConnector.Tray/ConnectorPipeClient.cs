using System.Text.Json;
using FoundryConnector.Ipc;
using FoundryConnector.Platform.Ipc;

namespace FoundryConnector.Tray;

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

    /// <summary>Pair this machine with a code from the web app. The credential is stored by the service; nothing of it comes back.</summary>
    Task<PairOutcome> PairAsync(string code, string machineName, CancellationToken cancellationToken);

    Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken);

    /// <summary>The folder of the sanitized log (readable by every user of the machine).</summary>
    Task<string> GetLogsFolderAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The named-pipe implementation: one request, one answer, a 10-second patience, the same shape the command line uses. A pipe that
/// is not there is not an error of the tray: the service is simply not running, and the tray says so in words.
/// </summary>
public sealed class ConnectorPipeClient : IConnectorPipeClient
{
    /// <summary>How long the tray waits for the service's answer before it says the service is not running.</summary>
    public static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(10);

    private readonly string _pipeName;

    public ConnectorPipeClient(string? pipeName = null)
    {
        _pipeName = pipeName ?? NamedPipeControlServer.DefaultName;
    }

    public async Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var data = await CallAsync(Operations.Status, null, cancellationToken).ConfigureAwait(false);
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

    public async Task<PairOutcome> PairAsync(string code, string machineName, CancellationToken cancellationToken)
    {
        var data = await CallAsync(Operations.Pair, new { code, name = machineName }, cancellationToken).ConfigureAwait(false);
        return data.Deserialize<PairOutcome>(PipeJson.Options)
            ?? throw new PipeCallFailedException("The service's answer is not understood.");
    }

    public async Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken)
    {
        var data = await CallAsync(Operations.RunChecks, null, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// One request, one answer. The answer's data is null for the operations that do not return anything (pause, resume); the
    /// caller decides what its own operation's data must be.
    /// </summary>
    private async Task<JsonElement> CallAsync(string op, object? args, CancellationToken cancellationToken)
    {
        var line = JsonSerializer.Serialize(new { op, args }, PipeJson.Options);
        string answerLine;
        try
        {
            answerLine = await NamedPipeControlClient.CallAsync(_pipeName, line, PipeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or
                                   InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No pipe, a pipe nobody answers, or a timeout: to the user it is one thing, the service is not running.
            throw new ServiceNotRunningException();
        }

        try
        {
            var response = JsonSerializer.Deserialize<PipeResponse>(answerLine, PipeJson.Options);
            if (response is null || !response.Ok)
            {
                throw new PipeCallFailedException(response?.Error ?? "The service's answer is not understood.");
            }

            return response.Data ?? throw new PipeCallFailedException("The service's answer is not understood.");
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
        : base("The connector service is not running. Start it with `foundry-connector run`, or install it with `foundry-connector install`.")
    {
    }
}

/// <summary>The service answered, and the answer was a refusal or a failure, in words.</summary>
public sealed class PipeCallFailedException(string message) : Exception(message);
