using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>What <c>OccipLab.Connector.Tray.exe --pair</c> opens (the setup program's "Pair this computer").</summary>
public sealed class PairLaunchTests
{
    private static StatusDto Status(bool paired) =>
        new(ConnectorState.Idle, "Desk PC", paired ? "Desk PC" : null, paired, false, null, [], null, null, null, "0.4.0");

    [Fact]
    public void A_computer_that_is_not_paired_opens_the_pairing_dialog()
    {
        Assert.Equal(PairLaunchTarget.PairingDialog, PairLaunch.Choose(Status(false)));
    }

    [Fact]
    public void A_paired_computer_opens_the_main_window()
    {
        Assert.Equal(PairLaunchTarget.MainWindow, PairLaunch.Choose(Status(true)));
    }

    [Fact]
    public void A_service_that_did_not_answer_opens_the_main_window_which_says_so()
    {
        Assert.Equal(PairLaunchTarget.MainWindow, PairLaunch.Choose(null));
    }
}
