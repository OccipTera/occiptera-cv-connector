using FoundryConnector.Ipc;

namespace FoundryConnector.Cli.Commands;

/// <summary>
/// <c>unpair</c> (Q35): removes the stored credential and tells the service to forget the machine. It goes through the control
/// pipe, so the running loop stops at once; with no service there is nothing to unpair at runtime, and the command says so.
/// </summary>
public sealed class UnpairCommand : Command
{
    public override string Name => "unpair";

    public override string Usage => "foundry-connector unpair";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var pipe = await PipeClient.CallAsync(Operations.Unpair, null, cancellationToken).ConfigureAwait(false);
        if (!pipe.ServicePresent)
        {
            context.Error(PipeClient.NotRunningMessage);
            return ExitCodes.ServiceNotRunning;
        }

        if (!pipe.Ok)
        {
            context.Error(pipe.Error ?? "The unpairing failed.");
            return ExitCodes.Failed;
        }

        context.Write("The machine is unpaired; its credential is gone.");
        return ExitCodes.Ok;
    }
}
