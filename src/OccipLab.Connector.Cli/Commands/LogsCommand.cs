namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>logs [--follow]</c> (Q35): prints the connector's log file; <c>--follow</c> keeps printing new lines (a poll every 500 ms,
/// Ctrl+C ends it with exit code 0). The file is sanitized by the writer, so printing it is safe.
/// </summary>
public sealed class LogsCommand : Command
{
    public override string Name => "logs";

    public override string Usage => "occiplab-connector logs [--follow]";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var args = ParsedArgs.Parse(context.Args);
        if (args.Positional.Count > 0)
        {
            throw new UsageException("logs takes no arguments, only --follow");
        }

        var path = Path.Combine(context.Paths.Logs, Defaults.LogFileName);
        try
        {
            if (!File.Exists(path))
            {
                context.Write("The connector has not written a log yet.");
                return ExitCodes.Ok;
            }

            if (!args.Has("follow"))
            {
                await foreach (var line in File.ReadLinesAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    context.Out.WriteLine(line);
                }

                return ExitCodes.Ok;
            }

            // Tail: read what is there, then keep printing what appears. A file the service is rolling is read from the start
            // of its new life; a file that disappears between polls is waited for.
            var position = 0L;
            while (true)
            {
                try
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (stream.Length < position)
                    {
                        position = 0; // the file rolled
                    }

                    stream.Seek(position, SeekOrigin.Begin);
                    using var reader = new StreamReader(stream);
                    string? line;
                    while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
                    {
                        context.Out.WriteLine(line);
                    }

                    position = stream.Length;
                    context.Out.Flush();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The file is being rolled or is gone for a moment: the next poll starts again.
                }

                await Task.Delay(Defaults.FollowPoll, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C ends the reading (and the follow) cleanly.
            return ExitCodes.Ok;
        }
    }
}
