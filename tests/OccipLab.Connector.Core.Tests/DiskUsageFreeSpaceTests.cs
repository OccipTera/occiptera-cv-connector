using OccipLab.Connector.Processes;

namespace OccipLab.Connector.Core.Tests;

public class DiskUsageFreeSpaceTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static Func<string, long?> Probe(long? value) => _ => value;

    [Fact]
    public void Below_the_floor_and_still_falling_is_true()
    {
        Assert.True(DiskUsage.BelowFloor("data", 5 * GiB, 10 * GiB, Probe(1 * GiB)));
    }

    [Fact]
    public void Below_the_floor_but_not_falling_is_false()
    {
        // The machine was already under the floor when the run started: equal free space is not a drop, and more free space is not either.
        Assert.False(DiskUsage.BelowFloor("data", 5 * GiB, 1 * GiB, Probe(1 * GiB)));
        Assert.False(DiskUsage.BelowFloor("data", 5 * GiB, 1 * GiB, Probe(2 * GiB)));
    }

    [Fact]
    public void Above_the_floor_is_false()
    {
        Assert.False(DiskUsage.BelowFloor("data", 5 * GiB, 10 * GiB, Probe(6 * GiB)));
    }

    [Fact]
    public void A_floor_of_zero_never_ends_a_run()
    {
        Assert.False(DiskUsage.BelowFloor("data", 0, 10 * GiB, Probe(1 * GiB)));
    }

    [Fact]
    public void An_unreadable_volume_is_false()
    {
        Assert.False(DiskUsage.BelowFloor("data", 5 * GiB, 10 * GiB, Probe(null)));
    }

    [Fact]
    public void A_run_that_started_without_a_reading_is_false()
    {
        Assert.False(DiskUsage.BelowFloor("data", 5 * GiB, null, Probe(1 * GiB)));
    }

    [Fact]
    public void FreeBytes_reads_the_real_volume_and_refuses_an_empty_folder()
    {
        var free = DiskUsage.FreeBytes(Path.GetTempPath());
        Assert.NotNull(free);
        Assert.True(free > 0);
        Assert.Null(DiskUsage.FreeBytes(""));
    }

    [Fact]
    public void FreeBytes_of_a_missing_folder_reads_its_nearest_existing_ancestor()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "role-cache", "deeper");
        var free = DiskUsage.FreeBytes(missing);
        Assert.NotNull(free);
        Assert.True(free > 0);
    }
}
