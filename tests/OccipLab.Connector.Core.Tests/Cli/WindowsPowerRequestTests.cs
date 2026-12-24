using System.Runtime.InteropServices;
using OccipLab.Connector.Cli.Host;

namespace OccipLab.Connector.Core.Tests.Cli;

public sealed class WindowsPowerRequestTests
{
    [Fact]
    public void The_power_status_structure_is_the_size_windows_writes()
    {
        // SYSTEM_POWER_STATUS: four bytes and two 32-bit values. A smaller declaration lets the operating system overrun the buffer.
        Assert.Equal(12, Marshal.SizeOf<WindowsPowerRequest.SystemPowerStatus>());
    }

    [Fact]
    public void Asking_whether_the_machine_is_on_battery_and_holding_it_awake_do_not_fail()
    {
        var power = new WindowsPowerRequest();

        _ = power.OnBattery;
        using var hold = power.HoldSystemAwake("test");
        hold.Dispose();
        hold.Dispose(); // a second dispose is harmless
    }
}
