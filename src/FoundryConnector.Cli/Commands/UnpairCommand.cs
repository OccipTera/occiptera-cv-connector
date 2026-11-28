using FoundryConnector.Ipc;

namespace FoundryConnector.Cli.Commands;

/// <summary>
/// <c>unpair [--best-effort]</c> (Q35, Q33): removes the stored credential and tells the service to forget the machine. It goes
/// through the control pipe, so the running loop stops at once; with no service there is nothing to unpair at runtime, and the
/// command says so. <c>--best-effort</c> (the uninstall's path) says so and exits 0 instead: the uninstall must never fail
/// because the unpairing could not reach the service.
/// </summary>
public sealed class UnpairCommand : Command
{
    public override string Name => "unpair";

    public override string Usage => "foundry-connector unpair [--best-effort]";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var args = ParsedArgs.Parse(context.Args);
        var bestEffort = args.Has("best-effort");

        var pipe = await PipeClient.CallAsync(Operations.Unpair, null, cancellationToken).ConfigureAwait(false);
        if (!pipe.ServicePresent)
        {
            if (bestEffort)
            {
                context.Write("The service is not running, so there was nothing to unpair at runtime.");
                return ExitCodes.Ok;
            }

            context.Error(PipeClient.NotRunningMessage);
            return ExitCodes.ServiceNotRunning;
        }

        if (!pipe.Ok)
        {
            if (bestEffort)
            {
                context.Write("The unpairing could not be finished; the uninstall continues.");
                return ExitCodes.Ok;
            }

            context.Error(pipe.Error ?? "The unpairing failed.");
            return ExitCodes.Failed;
        }

        context.Write("The machine is unpaired; its credential is gone.");
        return ExitCodes.Ok;
    }
}
