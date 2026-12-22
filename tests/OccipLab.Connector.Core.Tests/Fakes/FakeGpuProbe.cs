using OccipLab.Connector.Api;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>The machine's GPUs, as a test sets them: a test moves a GPU's free VRAM to take it from the loop.</summary>
public sealed class FakeGpuProbe : IGpuProbe
{
    public List<GpuInfo> Gpus { get; set; } = [];

    public int ProbeCount { get; private set; }

    public Task<IReadOnlyList<GpuInfo>> ProbeAsync(CancellationToken cancellationToken)
    {
        ProbeCount++;
        return Task.FromResult<IReadOnlyList<GpuInfo>>(Gpus);
    }

    public static GpuInfo Gpu(int index, string uuid, int vramMb, int freeVramMb) =>
        new(index, uuid, $"NVIDIA Test {index}", vramMb, freeVramMb, "8.6", "581.15");
}
