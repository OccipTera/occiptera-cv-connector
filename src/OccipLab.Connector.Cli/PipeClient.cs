using System.Text.Json;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform.Ipc;

namespace OccipLab.Connector.Cli;

/// <summary>The answer of one call to the running service, or the fact that there is no service to call.</summary>
public sealed record PipeResult(bool ServicePresent, bool Ok, string? Error, JsonElement? Data);

/// <summary>
/// The command line's end of the control pipe (Q35): one request, one answer, a 10-second patience. A pipe that is not there is
/// not an error of the command: the service is simply not running, and the command says how to start it and exits 3.
/// </summary>
public static class PipeClient
{
    public const string NotRunningMessage =
        "The connector service is not running. Start it with `occiplab-connector run`, or install it with `occiplab-connector install`.";

    /// <summary>
    /// The transport the commands use to reach the service. Production is the named pipe; a test swaps in its own, so the
    /// commands can be checked against a fake control without a service.
    /// </summary>
    public static Func<string, object?, CancellationToken, Task<PipeResult>> Transport { get; set; } =
        RealTransportAsync;

    public static Task<PipeResult> CallAsync(string op, object? args, CancellationToken cancellationToken) =>
        Transport(op, args, cancellationToken);

    private static async Task<PipeResult> RealTransportAsync(string op, object? args, CancellationToken cancellationToken)
    {
        var line = JsonSerializer.Serialize(new { op, args }, PipeJson.Options);
        string answerLine;
        try
        {
            answerLine = await NamedPipeControlClient.CallAsync(Defaults.PipeName, line, Defaults.PipeTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OccipLab.Connector.Platform.Ipc.UntrustedPipeServerException ex)
        {
            // Something is on the pipe, and it is not the connector: say so, never "not running" and never send it anything.
            return new PipeResult(false, false, "A program is using the connector's pipe name and is not the connector service (" + ex.Message + ").", null);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or
                                   InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No pipe, a pipe nobody answers, or a timeout: to the user it is one thing, the service is not running.
            return new PipeResult(false, false, NotRunningMessage, null);
        }

        try
        {
            var response = JsonSerializer.Deserialize<PipeResponse>(answerLine, PipeJson.Options);
            return response is null
                ? new PipeResult(true, false, "The service's answer is not understood.", null)
                : new PipeResult(true, response.Ok, response.Error, response.Data);
        }
        catch (JsonException)
        {
            return new PipeResult(true, false, "The service's answer is not understood.", null);
        }
    }
}
