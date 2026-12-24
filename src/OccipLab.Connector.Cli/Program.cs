using OccipLab.Connector.Platform;
using OccipLab.Connector.Paths;
using CommandTable = OccipLab.Connector.Cli.Commands.Commands;

namespace OccipLab.Connector.Cli;

/// <summary>
/// The entry point (Q35): the command table, the usage, and the exit codes. A wrong argument prints the usage line of that
/// command and exits 2; a service that is not running exits 3; a command that needs administrator rights exits 4.
/// </summary>
internal static class Program
{
    private const string ProgramName = "occiplab-connector";

    private static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            return await DispatchAsync(args, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Ok;
        }
    }

    internal static async Task<int> DispatchAsync(
        string[] args, CancellationToken cancellationToken, TextWriter? outWriter = null, TextWriter? errWriter = null, IPaths? paths = null)
    {
        var @out = outWriter ?? Console.Out;
        var @err = errWriter ?? Console.Error;

        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintUsage(@out);
            return args.Length == 0 ? ExitCodes.BadUsage : ExitCodes.Ok;
        }

        var name = args[0];
        var command = CommandTable.Find(name);
        if (command is null)
        {
            @err.WriteLine($"the command '{name}' is not known");
            PrintUsage(@err);
            return ExitCodes.BadUsage;
        }

        var rest = args[1..];
        if (rest.Length > 0 && rest[0] is "--help" or "-h")
        {
            @out.WriteLine(command.Usage);
            return ExitCodes.Ok;
        }

        var context = new CommandContext
        {
            Args = rest,
            Out = @out,
            Err = @err,
            Paths = paths ?? ConnectorPaths.ForThisMachine(),
        };

        try
        {
            return await command.RunAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (UsageException ex)
        {
            @err.WriteLine(ex.Message);
            @err.WriteLine(command.Usage);
            return ExitCodes.BadUsage;
        }
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine($"{ProgramName}: run OccipLab work on this computer's NVIDIA GPU");
        writer.WriteLine();
        writer.WriteLine("commands:");
        foreach (var command in CommandTable.All)
        {
            writer.WriteLine($"  {command.Usage}");
        }
    }
}
