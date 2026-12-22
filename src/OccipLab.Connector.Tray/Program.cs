using System.Windows;
using System.Windows.Threading;
using OccipLab.Connector.Tray.Windows;
using OccipLab.Connector.Tray.Theming;

namespace OccipLab.Connector.Tray;

/// <summary>
/// The tray's entry point (04 section 2a): one tray per signed-in user, started at logon and by the installer. The tray holds no secret and reads no
/// config of its own; it talks to the service over the local pipe, and the service's pipe is the only way anything of the machine's state reaches it.
/// </summary>
internal static class Program
{
    /// <summary>Open the main window as soon as the tray is up (the Start menu entry and the installer's "Open OccipLab Connector").</summary>
    public const string OpenArgument = "--open";

    /// <summary>Open the pairing dialog when this computer is not paired, the main window when it is (the setup program's "Pair this computer").</summary>
    public const string PairArgument = "--pair";

    [STAThread]
    private static void Main(string[] args)
    {
        // One tray per signed-in user. A second start (the Start menu entry while the tray is already up, the installer's "Open OccipLab Connector")
        // adds no second icon: it tells the first to bring its window forward, and leaves.
        var pair = HasArgument(args, PairArgument);
        using var singleInstance = new SingleInstance();
        if (!singleInstance.TryBecomeFirst())
        {
            if (pair)
            {
                singleInstance.SignalPair();
            }
            else
            {
                singleInstance.SignalFirst();
            }

            return;
        }

        // Restart Manager closes the tray when an upgrade needs its files; registered, it starts again by itself when the upgrade is done.
        _ = RestartRegistration.Register();

        // No App.xaml: the application object is made here, and the theme service loads the resource dictionaries into it.
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var theme = ThemeService.CreateDefault();
        var controller = new TrayController(new ConnectorPipeClient());
        using var tray = new TrayApp(controller, theme);
        HookUnhandledExceptions(application, theme);

        singleInstance.WaitForSignals(() => application.Dispatcher.BeginInvoke(tray.OpenApplication));
        singleInstance.WaitForPairSignals(() => application.Dispatcher.BeginInvoke(tray.ShowPairingOrMainWindow));
        if (pair)
        {
            application.Dispatcher.BeginInvoke(tray.ShowPairingOrMainWindow);
        }
        else if (HasArgument(args, OpenArgument))
        {
            application.Dispatcher.BeginInvoke(tray.OpenApplication);
        }

        application.Run();
    }

    internal static bool HasArgument(IEnumerable<string> args, string argument) =>
        args.Any(a => string.Equals(a, argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Nothing ends the tray without a trace: an exception on the UI thread is logged and shown, and the tray stays up; one on any other thread, or in a
    /// task nobody awaited, is logged (the runtime ends the process for the first kind, so that entry is the only record).
    /// </summary>
    private static void HookUnhandledExceptions(Application application, ThemeService theme)
    {
        var log = TrayLog.Default;
        var showing = false;
        application.DispatcherUnhandledException += (_, e) =>
        {
            log.Write("Unhandled exception on the UI thread", e.Exception);
            e.Handled = true;

            // Every occurrence is logged, but only one error window is open at a time: a failure inside that window, or a timer that keeps failing,
            // must not stack up dialogs.
            if (showing)
            {
                return;
            }

            showing = true;
            try
            {
                ConfirmWindow.Inform(theme, null, TrayStatusViewModel.AppTitle, ErrorMessage(log));
            }
            catch (Exception ex)
            {
                log.Write("Could not show the error window", ex);
            }
            finally
            {
                showing = false;
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                log.Write("Unhandled exception, the tray is closing", ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Write("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>What the person is told when something unexpected happens.</summary>
    internal static string ErrorMessage(TrayLog log) => $"Something went wrong. OccipLab Connector is still running. Details are in {log.FilePath}.";
}
