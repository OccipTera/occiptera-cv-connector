using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>pause</c> (Q35): stops taking new work; a running job continues. The flag is stored in the config by the service, so it
/// survives a restart, and the web app shows the machine as paused.
/// </summary>
public sealed class PauseCommand : Command
{
    public override string Name => "pause";

    public override string Usage => "occiplab-connector pause";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var pipe = await PipeClient.CallAsync(Operations.Pause, null, cancellationToken).ConfigureAwait(false);
        if (!pipe.ServicePresent)
        {
            context.Error(PipeClient.NotRunningMessage);
            return ExitCodes.ServiceNotRunning;
        }

        if (!pipe.Ok)
        {
            context.Error(pipe.Error ?? "The pause failed.");
            return ExitCodes.Failed;
        }

        context.Write("The connector will not take new work until it is resumed.");
        return ExitCodes.Ok;
    }
}

/// <summary><c>resume</c> (Q35): starts taking new work again.</summary>
public sealed class ResumeCommand : Command
{
    public override string Name => "resume";

    public override string Usage => "occiplab-connector resume";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var pipe = await PipeClient.CallAsync(Operations.Resume, null, cancellationToken).ConfigureAwait(false);
        if (!pipe.ServicePresent)
        {
            context.Error(PipeClient.NotRunningMessage);
            return ExitCodes.ServiceNotRunning;
        }

        if (!pipe.Ok)
        {
            context.Error(pipe.Error ?? "The resume failed.");
            return ExitCodes.Failed;
        }

        context.Write("The connector takes new work again.");
        return ExitCodes.Ok;
    }
}

/// <summary>
/// <c>stop</c> (Q35): ends the current run as stopped by the user (02 section 5, <c>user_stopped</c>); the web app offers to run
/// it again. It goes through the control pipe like the other service commands.
/// </summary>
public sealed class StopCommand : Command
{
    public override string Name => "stop";

    public override string Usage => "occiplab-connector stop";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var pipe = await PipeClient.CallAsync(Operations.StopCurrentRun, null, cancellationToken).ConfigureAwait(false);
        if (!pipe.ServicePresent)
        {
            context.Error(PipeClient.NotRunningMessage);
            return ExitCodes.ServiceNotRunning;
        }

        if (!pipe.Ok)
        {
            context.Error(pipe.Error ?? "The stop failed.");
            return ExitCodes.Failed;
        }

        var stopped = pipe.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } data
            && data.TryGetProperty("stopped", out var value)
            && value.GetBoolean();
        context.Write(stopped ? "The current run is being stopped." : "Nothing is running.");
        return ExitCodes.Ok;
    }
}
