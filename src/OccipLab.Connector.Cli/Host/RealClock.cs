using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Cli.Host;

/// <summary>The real clock: the only one a production start uses; tests give the loop their own.</summary>
public sealed class RealClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
}
