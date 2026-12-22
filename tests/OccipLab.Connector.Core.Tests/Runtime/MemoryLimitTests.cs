using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

public sealed class MemoryLimitTests
{
    [Fact]
    public void A_machine_with_plenty_of_memory_lets_a_run_use_about_three_quarters_of_it()
    {
        // The sandbox allows half as much again as the number it is given: 32 GB * 0.75 / 1.5 = 16 GB given, 24 GB allowed.
        Assert.Equal(16384, NativeWorkloadRuntime.MemoryLimitFor(8000, 32768));
    }

    [Fact]
    public void The_servers_figure_is_never_lowered()
    {
        Assert.Equal(8000, NativeWorkloadRuntime.MemoryLimitFor(8000, 8192));
        Assert.Equal(20000, NativeWorkloadRuntime.MemoryLimitFor(20000, 16384));
    }
}
