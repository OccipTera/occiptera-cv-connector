namespace OccipLab.Connector.Tray.Tests;

/// <summary>One tray per user: the second start tells the first to show its window and leaves.</summary>
public sealed class SingleInstanceTests
{
    private static (string Mutex, string Show) Names()
    {
        var id = Guid.NewGuid().ToString("N");
        return ($@"Local\OccipLab.Connector.Tests.{id}", $@"Local\OccipLab.Connector.Tests.{id}.Show");
    }

    [Fact]
    public void The_default_names_are_per_user_and_as_designed()
    {
        Assert.Equal(@"Local\OccipLabConnector.Tray", SingleInstance.DefaultMutexName);
        Assert.Equal(@"Local\OccipLabConnector.Tray.Show", SingleInstance.DefaultShowEventName);
    }

    [Fact]
    public void Only_the_first_start_becomes_the_tray()
    {
        var (mutex, show) = Names();
        using var first = new SingleInstance(mutex, show);
        using var second = new SingleInstance(mutex, show);

        Assert.True(first.TryBecomeFirst());
        Assert.False(second.TryBecomeFirst());
    }

    [Fact]
    public void A_later_start_signals_the_first_which_shows_its_window()
    {
        var (mutex, show) = Names();
        using var first = new SingleInstance(mutex, show);
        using var second = new SingleInstance(mutex, show);
        using var signalled = new ManualResetEventSlim();
        Assert.True(first.TryBecomeFirst());
        first.WaitForSignals(signalled.Set);

        Assert.False(second.TryBecomeFirst());
        second.SignalFirst();

        Assert.True(signalled.Wait(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void A_signal_sent_before_the_first_one_waits_is_not_lost()
    {
        var (mutex, show) = Names();
        using var first = new SingleInstance(mutex, show);
        using var second = new SingleInstance(mutex, show);
        using var signalled = new ManualResetEventSlim();
        Assert.True(first.TryBecomeFirst());
        Assert.False(second.TryBecomeFirst());
        second.SignalFirst();

        first.WaitForSignals(signalled.Set);

        Assert.True(signalled.Wait(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Each_later_start_is_a_new_signal()
    {
        var (mutex, show) = Names();
        using var first = new SingleInstance(mutex, show);
        using var second = new SingleInstance(mutex, show);
        var count = 0;
        using var twice = new ManualResetEventSlim();
        Assert.True(first.TryBecomeFirst());
        first.WaitForSignals(() =>
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                twice.Set();
            }
        });
        Assert.False(second.TryBecomeFirst());

        second.SignalFirst();
        SpinWait.SpinUntil(() => Volatile.Read(ref count) >= 1, TimeSpan.FromSeconds(5));
        second.SignalFirst();

        Assert.True(twice.Wait(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void After_the_first_one_ends_the_next_start_becomes_the_tray()
    {
        var (mutex, show) = Names();
        var first = new SingleInstance(mutex, show);
        Assert.True(first.TryBecomeFirst());
        first.Dispose();

        using var next = new SingleInstance(mutex, show);

        Assert.True(next.TryBecomeFirst());
    }

    [Fact]
    public void A_pair_signal_reaches_the_first_start_and_does_not_count_as_a_show_signal()
    {
        var (mutex, show) = Names();
        using var first = new SingleInstance(mutex, show);
        using var second = new SingleInstance(mutex, show);
        using var paired = new ManualResetEventSlim();
        using var shown = new ManualResetEventSlim();
        Assert.True(first.TryBecomeFirst());
        first.WaitForPairSignals(paired.Set);
        first.WaitForSignals(shown.Set);
        Assert.False(second.TryBecomeFirst());

        second.SignalPair();

        Assert.True(paired.Wait(TimeSpan.FromSeconds(30)));
        Assert.False(shown.Wait(TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public void A_pair_signal_sent_before_the_first_one_waits_is_not_lost()
    {
        var (mutex, show) = Names();
        using var first = new SingleInstance(mutex, show);
        using var second = new SingleInstance(mutex, show);
        using var paired = new ManualResetEventSlim();
        Assert.True(first.TryBecomeFirst());
        Assert.False(second.TryBecomeFirst());
        second.SignalPair();

        first.WaitForPairSignals(paired.Set);

        Assert.True(paired.Wait(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void The_default_pair_event_is_per_user()
    {
        Assert.Equal(@"Local\OccipLabConnector.Tray.Pair", SingleInstance.DefaultPairEventName);
    }
}
