using OccipLab.Connector.Api;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests;

public sealed class CachedGpuProbeTests
{
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeGpuProbe _inner = new();

    public CachedGpuProbeTests() => _inner.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));

    [Fact]
    public async Task Ten_calls_in_one_second_probe_the_machine_once()
    {
        var probe = new CachedGpuProbe(_inner, _clock);
        for (var i = 0; i < 10; i++)
        {
            Assert.Single(await probe.ProbeAsync(CancellationToken.None));
            _clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(1, _inner.ProbeCount);
    }

    [Fact]
    public async Task The_answer_is_probed_again_once_it_is_five_seconds_old()
    {
        var probe = new CachedGpuProbe(_inner, _clock);
        await probe.ProbeAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(4.9));
        await probe.ProbeAsync(CancellationToken.None);
        Assert.Equal(1, _inner.ProbeCount);

        _clock.Advance(TimeSpan.FromSeconds(0.2));
        _inner.Gpus[0] = FakeGpuProbe.Gpu(0, "GPU-1", 24576, 100);
        var fresh = await probe.ProbeAsync(CancellationToken.None);
        Assert.Equal(2, _inner.ProbeCount);
        Assert.Equal(100, fresh[0].FreeVramMb);
    }

    [Fact]
    public async Task A_fresh_probe_skips_the_cache_and_refreshes_it_for_everyone()
    {
        var probe = new CachedGpuProbe(_inner, _clock);
        await probe.ProbeAsync(CancellationToken.None);
        _inner.Gpus[0] = FakeGpuProbe.Gpu(0, "GPU-1", 24576, 50);

        Assert.Equal(50, (await probe.ProbeFreshAsync(CancellationToken.None))[0].FreeVramMb);
        Assert.Equal(50, (await probe.ProbeAsync(CancellationToken.None))[0].FreeVramMb);
        Assert.Equal(2, _inner.ProbeCount);
    }

    [Fact]
    public async Task A_probe_that_failed_is_not_kept()
    {
        var failing = new FailingOnceProbe();
        var probe = new CachedGpuProbe(failing, _clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ProbeAsync(CancellationToken.None));
        Assert.Empty(await probe.ProbeAsync(CancellationToken.None));
        Assert.Equal(2, failing.Calls);
    }

    private sealed class FailingOnceProbe : IGpuProbe
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<GpuInfo>> ProbeAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Calls == 1 ? throw new InvalidOperationException("nvidia-smi is not there") : Task.FromResult<IReadOnlyList<GpuInfo>>([]);
        }
    }
}
