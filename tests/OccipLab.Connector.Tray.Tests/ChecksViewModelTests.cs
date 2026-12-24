using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>The checks window's words (04 section 2a): the passed count, one row per check, each failure with its fix.</summary>
public sealed class ChecksViewModelTests
{
    [Fact]
    public void All_passed_says_all_checks_passed()
    {
        var view = new ChecksViewModel("Desk PC", "0.1.0",
        [
            new CheckResult("NVIDIA driver 581.15", true, null),
            new CheckResult("OccipLab server reachable", true, null),
        ]);

        Assert.Equal("All checks passed", view.Heading);
        Assert.True(view.AllPassed);
        Assert.Equal(2, view.Rows.Count);
        Assert.All(view.Rows, r => Assert.True(r.Passed));
    }

    [Fact]
    public void A_failure_counts_and_carries_its_fix()
    {
        var view = new ChecksViewModel("Desk PC", "0.1.0",
        [
            new CheckResult("NVIDIA driver 581.15", true, null),
            new CheckResult("Training runtime not downloaded yet", false, "It downloads before the first training run. Get it now to start training without waiting."),
            new CheckResult("GPU test", true, null),
        ]);

        Assert.Equal("2 of 3 checks passed", view.Heading);
        Assert.False(view.AllPassed);
        var failed = view.Rows.Single(r => !r.Passed);
        Assert.Equal("Training runtime not downloaded yet", failed.Name);
        Assert.Contains("downloads before the first training run", failed.Fix);
    }

    [Fact]
    public void The_machine_line_names_the_machine_and_the_version()
    {
        var view = new ChecksViewModel("Desk PC", "0.1.0", [new CheckResult("Disk space", true, null)]);

        Assert.Contains("Desk PC", view.MachineLine);
        Assert.Contains("0.1.0", view.MachineLine);
    }
}
