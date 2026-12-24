using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Cli;

/// <summary>
/// The context a command body runs with: the arguments after the command name, the streams to write to (tests give it fakes),
/// and the machine's folders.
/// </summary>
public sealed class CommandContext
{
    public required string[] Args { get; init; }

    public required TextWriter Out { get; init; }

    public required TextWriter Err { get; init; }

    public required IPaths Paths { get; init; }

    public void Write(string message) => Out.WriteLine(message);

    public void Error(string message) => Err.WriteLine(message);
}

/// <summary>
/// One command of the table: its name, the usage line printed when the arguments are wrong, and the body. A body that cannot
/// understand its arguments throws <see cref="UsageException"/>; the dispatcher turns that into the usage line and exit code 2.
/// </summary>
public abstract class Command
{
    public abstract string Name { get; }

    public abstract string Usage { get; }

    public abstract Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken);
}

/// <summary>The arguments of a command are not what it accepts; the message is the sentence printed before the usage line.</summary>
public sealed class UsageException(string message) : Exception(message);
