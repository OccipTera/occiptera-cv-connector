using System.Windows.Forms;

namespace FoundryConnector.Tray;

/// <summary>
/// The tray's entry point (04 section 2a): one tray per signed-in user, started at logon and by the installer. The tray holds no
/// secret and reads no config of its own; it talks to the service over the local pipe, and the service's pipe is the only way
/// anything of the machine's state reaches it.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // One tray per signed-in user: a second start (the installer's "Open Foundry Connector" while the tray is already up)
        // does not add a second icon.
        using var singleInstance = new Mutex(true, @"Local\FoundryConnector.Tray", out var createdNew);
        if (!createdNew)
        {
            return;
        }

        ApplicationConfiguration.Initialize();
        var controller = new TrayController(new ConnectorPipeClient());
        Application.Run(new TrayForm(controller));
    }
}
