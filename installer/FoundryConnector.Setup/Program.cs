using WixToolset.BootstrapperApplicationApi;

namespace FoundryConnector.Setup;

/// <summary>
/// FoundryConnectorSetup.exe's own bootstrapper application. WiX 5 starts it as a separate process and talks to it over a pipe;
/// <see cref="ManagedBootstrapperApplication.Run"/> is the hand-over. It runs unelevated: only the engine's elevated process runs the MSI.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ManagedBootstrapperApplication.Run(new SetupApplication());
    }
}
