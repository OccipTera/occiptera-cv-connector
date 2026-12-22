namespace OccipLab.Connector.Gpu;

/// <summary>One command's result: the exit code and the standard output, never the environment it ran in.</summary>
public sealed record CommandResult(int ExitCode, string Output);

/// <summary>Runs a command and reports its output, so the probe can be tested without a driver or a machine.</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}
