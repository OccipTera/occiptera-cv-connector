using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Tray;

/// <summary>What the tray opens for <c>--pair</c>: the setup program's "Pair this computer" button.</summary>
public enum PairLaunchTarget
{
    /// <summary>The pairing dialog: this computer is not paired yet.</summary>
    PairingDialog,

    /// <summary>The main window: already paired, or the service did not answer (the window says so in words).</summary>
    MainWindow,
}

public static class PairLaunch
{
    /// <summary>The pairing dialog while the service says this computer is not paired; the main window otherwise, and when the service did not answer.</summary>
    public static PairLaunchTarget Choose(StatusDto? status) =>
        status is { Paired: false } ? PairLaunchTarget.PairingDialog : PairLaunchTarget.MainWindow;
}
