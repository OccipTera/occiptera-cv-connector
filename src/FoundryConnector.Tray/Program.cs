using System.Windows;
using FoundryConnector.Tray.Theming;

namespace FoundryConnector.Tray;

/// <summary>
/// The tray's entry point (04 section 2a): one tray per signed-in user, started at logon and by the installer. The tray holds no secret and reads no
/// config of its own; it talks to the service over the local pipe, and the service's pipe is the only way anything of the machine's state reaches it.
/// </summary>
internal static class Program
{
    /// <summary>Open the main window as soon as the tray is up (the Start menu entry and the installer's "Open Foundry Connector").</summary>
    public const string OpenArgument = "--open";

    [STAThread]
    private static void Main(string[] args)
    {
        // One tray per signed-in user. A second start (the Start menu entry while the tray is already up, the installer's "Open Foundry Connector")
        // adds no second icon: it tells the first to bring its window forward, and leaves.
        using var singleInstance = new SingleInstance();
        if (!singleInstance.TryBecomeFirst())
        {
            singleInstance.SignalFirst();
            return;
        }

        // No App.xaml: the application object is made here, and the theme service loads the resource dictionaries into it.
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var theme = ThemeService.CreateDefault();
        var controller = new TrayController(new ConnectorPipeClient());
        using var tray = new TrayApp(controller, theme);

        singleInstance.WaitForSignals(() => application.Dispatcher.BeginInvoke(tray.ShowMainWindow));
        if (args.Any(a => string.Equals(a, OpenArgument, StringComparison.OrdinalIgnoreCase)))
        {
            application.Dispatcher.BeginInvoke(tray.ShowMainWindow);
        }

        application.Run();
    }
}
