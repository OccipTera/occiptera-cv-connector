using System.Globalization;
using System.Text.Json;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>status [--json]</c> (Q35): the account and machine name, the state, the GPUs, the current run and the last error, as the
/// running service sees it. <c>--json</c> prints the DTO as JSON; the plain form is sentences. The answer comes from the pipe,
/// whose types hold no credential, so nothing secret can be printed.
/// </summary>
public sealed class StatusCommand : Command
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public override string Name => "status";

    public override string Usage => "occiplab-connector status [--json]";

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
        if (status.PausedUntil is { } pausedUntil)
        {
            var local = TimeZoneInfo.ConvertTime(pausedUntil, TimeZoneInfo.Local);
            context.Write($"Paused until {local.ToString("HH:mm", CultureInfo.InvariantCulture)}");
        }

        foreach (var gpu in status.Gpus)
        {
            context.Write($"GPU: {gpu.Name}, {gpu.FreeVramMb} of {gpu.VramMb} MB free{GpuSuffix(gpu)}");
        }

        if (status.CurrentRun is { } run)
        {
            context.Write($"Running: {run.JobName} ({run.Kind})");
        }

        if (status.Preparing is { } preparing)
        {
            context.Write($"Preparing: {preparing.Role} {preparing.Version}, {preparing.DoneMb} of {preparing.TotalMb} MB");
        }

        if (status.Runs is not null)
        {
            foreach (var item in status.Runs)
            {
                context.Write(RunLine(item));
            }
        }

        if (status.Runtimes is not null)
        {
            foreach (var runtime in status.Runtimes)
            {
                context.Write(RuntimeLine(runtime));
            }
        }

        if (status.Attention is { } attention)
        {
            context.Write($"Last error: {attention}");
        }

        return ExitCodes.Ok;
    }

    private static string GpuSuffix(GpuStatus gpu)
    {
        if (!gpu.Enabled)
        {
            return " - turned off";
        }

        return string.IsNullOrEmpty(gpu.InUseBy) ? string.Empty : $" - in use by {gpu.InUseBy}";
    }

    private static string RunLine(RunStatus run)
    {
        var name = run.JobName ?? run.AttemptId;
        var line = $"Run  {run.Kind} \"{name}\"";

        if (run.Percent is { } percent)
        {
            line += $" - {Math.Round(percent).ToString(CultureInfo.InvariantCulture)}%";
        }

        if (run.Stage is { } stage && run.CurrentFrame is { } currentFrame && run.TotalFrames is { } totalFrames)
        {
            line += $" ({stage} {currentFrame} of {totalFrames})";
        }

        return run.Phase switch
        {
            RunPhase.Stopping => line + " - stopping",
            RunPhase.Preparing => line + " - preparing",
            _ => line,
        };
    }

    private static string RuntimeLine(RuntimeStatus runtime)
    {
        var done = Gb(runtime.DoneBytes);
        var total = Gb(runtime.TotalBytes);
        var phrase = runtime.Phase switch
        {
            RuntimePhase.Ready => "ready",
            RuntimePhase.Missing => $"not downloaded ({total} GB)",
            RuntimePhase.Paused => $"paused at {done} of {total} GB",
            RuntimePhase.Failed => runtime.Problem is { } problem ? $"failed: {problem}" : "failed",
            _ => $"downloading {done} of {total} GB",
        };

        return $"Runtime  {runtime.Role} {runtime.Version} - {phrase}";
    }

    private static string Gb(long bytes)
    {
        return (bytes / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture);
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
