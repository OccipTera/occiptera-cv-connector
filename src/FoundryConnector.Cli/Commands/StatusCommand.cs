using System.Text.Json;
using FoundryConnector.Ipc;

namespace FoundryConnector.Cli.Commands;

/// <summary>
/// <c>status [--json]</c> (Q35): the account and machine name, the state, the GPUs, the current run and the last error, as the
/// running service sees it. <c>--json</c> prints the DTO as JSON; the plain form is sentences. The answer comes from the pipe,
/// whose types hold no credential, so nothing secret can be printed.
/// </summary>
public sealed class StatusCommand : Command
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public override string Name => "status";

    public override string Usage => "foundry-connector status [--json]";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var args = ParsedArgs.Parse(context.Args);
        var json = args.Has("json");

        var pipe = await PipeClient.CallAsync(Operations.Status, null, cancellationToken).ConfigureAwait(false);
        if (!pipe.ServicePresent)
        {
            context.Error(PipeClient.NotRunningMessage);
            return ExitCodes.ServiceNotRunning;
        }

        if (!pipe.Ok || pipe.Data is not { ValueKind: System.Text.Json.JsonValueKind.Object })
        {
            context.Error(pipe.Error ?? "The service's answer is not understood.");
            return ExitCodes.Failed;
        }

        if (json)
        {
            context.Write(JsonSerializer.Serialize(pipe.Data.Value, Indented));
            return ExitCodes.Ok;
        }

        var status = pipe.Data.Value.Deserialize<StatusDto>(PipeJson.Options);
        if (status is null)
        {
            context.Error("The service's answer is not understood.");
            return ExitCodes.Failed;
        }

        context.Write($"Machine: {status.MachineName}");
        context.Write($"State: {StateSentence(status)}");
        foreach (var gpu in status.Gpus)
        {
            context.Write($"GPU: {gpu.Name}, {gpu.FreeVramMb} of {gpu.VramMb} MB free");
        }

        if (status.CurrentRun is { } run)
        {
            context.Write($"Running: {run.JobName} ({run.Kind})");
        }

        if (status.Preparing is { } preparing)
        {
            context.Write($"Preparing: {preparing.Role} {preparing.Version}, {preparing.DoneMb} of {preparing.TotalMb} MB");
        }

        if (status.Attention is { } attention)
        {
            context.Write($"Last error: {attention}");
        }

        return ExitCodes.Ok;
    }

    private static string StateSentence(StatusDto status)
    {
        if (!status.Paired)
        {
            return "not paired";
        }

        return status.State switch
        {
            ConnectorState.Paused => "paused",
            ConnectorState.Busy => "working",
            ConnectorState.Preparing => "preparing a bundle",
            ConnectorState.NeedsAttention => "update required",
            _ => "waiting for a connection",
        };
    }
}
