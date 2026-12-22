using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>
/// A clock that only moves when a test tells it to, so no test ever sleeps. <see cref="Advance"/> moves it and completes the delays it has reached;
/// <see cref="DelayAsync"/> completes only once the clock has reached the delay's end. With <see cref="AutoAdvance"/> on, a delay completes at once and moves the
/// clock by its length (for code that only waits, such as a retry backoff, where the test cares what was waited, not when).
/// </summary>
public sealed class FakeClock : IClock
{
    private readonly object _gate = new();
    private readonly List<(DateTimeOffset Target, TaskCompletionSource Tcs)> _pending = [];
    private DateTimeOffset _now;

    public FakeClock(DateTimeOffset start = default)
    {
        _now = start;
    }

    /// <summary>Complete every delay at once, moving the clock by its length.</summary>
    public bool AutoAdvance { get; set; }

    public DateTimeOffset UtcNow
    {
        get
        {
            lock (_gate)
            {
                return _now;
            }
        }
    }

    /// <summary>The delays asked for, in order, for a test to assert the backoff.</summary>
    public List<TimeSpan> Delays { get; } = [];

    public void Advance(TimeSpan by)
    {
        List<TaskCompletionSource> due;
        lock (_gate)
        {
            _now += by;
            due = _pending.Where(p => p.Target <= _now).Select(p => p.Tcs).ToList();
            _pending.RemoveAll(p => p.Target <= _now);
        }

        foreach (var tcs in due)
        {
            tcs.TrySetResult();
        }
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Delays.Add(delay);
            if (delay <= TimeSpan.Zero)
            {
                return Task.CompletedTask;
            }

            if (AutoAdvance)
            {
                _now += delay;
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Add((_now + delay, tcs));
            if (cancellationToken.CanBeCanceled)
            {
                // A cancelled wait ends the delay at once, as a real wait would.
                cancellationToken.Register(() =>
                {
                    lock (_gate)
                    {
                        _pending.RemoveAll(p => ReferenceEquals(p.Tcs, tcs));
                    }

                    tcs.TrySetCanceled(cancellationToken);
                });
            }

            return tcs.Task;
        }
    }
}
