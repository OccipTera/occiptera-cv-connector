using System.Text.Json;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>unpair [--best-effort]</c> (Q35, Q33): the service tells the server to forget the machine (best effort), removes the stored
/// credential and stops the running loop. It goes through the control pipe; when the server could not be reached the answer says the
/// entry in the web app must be removed there. With no service there is nothing to unpair at runtime, and the
/// command says so. <c>--best-effort</c> (the uninstall's path) says so and exits 0 instead: the uninstall must never fail
/// because the unpairing could not reach the service.
/// </summary>
public sealed class UnpairCommand : Command
{
    public override string Name => "unpair";

    public override string Usage => "occiplab-connector unpair [--best-effort]";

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

        context.Write(OutcomeMessage(pipe.Data) ?? "The machine is unpaired; its credential is gone.");
        return ExitCodes.Ok;
    }

    /// <summary>The service's own words about what was done (an older service sends none), so a server that could not be told is never reported as a clean unpairing.</summary>
    private static string? OutcomeMessage(System.Text.Json.JsonElement? data)
    {
        if (data is not { ValueKind: System.Text.Json.JsonValueKind.Object } element)
        {
            return null;
        }

        var outcome = element.Deserialize<UnpairOutcome>(PipeJson.Options);
        return string.IsNullOrWhiteSpace(outcome?.Message) ? null : outcome.Message;
    }
}
