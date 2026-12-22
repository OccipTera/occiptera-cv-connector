using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>
/// A worker process a test controls: it exits when the test says so, and a cancelled <see cref="WaitAsync"/> throws for that caller only,
/// as waiting on a real process that has not exited does.
/// </summary>
public sealed class FakeProcess : IRunningProcess
{
    private readonly TaskCompletionSource<ProcessExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool KillTreeCalled { get; private set; }

    public bool Disposed { get; private set; }

    public void Exit(ProcessExit exit) => _exit.TrySetResult(exit);

    // A cancelled wait ends that caller's wait only: the process itself is still running, as with a real one.
    public async Task<ProcessExit> WaitAsync(CancellationToken cancellationToken) =>
        await _exit.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

    public void KillTree() => KillTreeCalled = true;

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
