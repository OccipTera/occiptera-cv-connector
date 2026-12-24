using OccipLab.Connector.Api;

namespace OccipLab.Connector.Platform;

/// <summary>
/// The machine's GPUs, probed at most once in <see cref="Lifetime"/> (04 section 2a, design 25 section 6): the work loop and the control
/// pipe share one of these, so a window that asks for the status every second does not start <c>nvidia-smi</c> every second. A failed probe is
/// not kept. <see cref="ProbeFreshAsync"/> skips the cache for the one check that must see the GPUs as they are now. Two callers that arrive at
/// the same instant may both probe; the cache then holds the later answer, which costs one extra probe and nothing else.
/// </summary>
public sealed class CachedGpuProbe(IGpuProbe inner, IClock clock, TimeSpan? lifetime = null) : IGpuProbe
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private IReadOnlyList<GpuInfo>? _cached;
    private DateTimeOffset _cachedAt;

    public TimeSpan Lifetime { get; } = lifetime ?? DefaultLifetime;

    public Task<IReadOnlyList<GpuInfo>> ProbeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var age = clock.UtcNow - _cachedAt;
            if (_cached is not null && age >= TimeSpan.Zero && age < Lifetime)
            {
                return Task.FromResult(_cached);
            }
        }

        return ProbeFreshAsync(cancellationToken);
    }

    /// <summary>Probes now and refreshes the cache for everyone.</summary>
    public async Task<IReadOnlyList<GpuInfo>> ProbeFreshAsync(CancellationToken cancellationToken)
    {
        var gpus = await inner.ProbeAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _cached = gpus;
            _cachedAt = clock.UtcNow;
        }

        return gpus;
    }
}
