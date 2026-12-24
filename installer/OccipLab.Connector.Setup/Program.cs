using WixToolset.BootstrapperApplicationApi;

namespace OccipLab.Connector.Setup;

/// <summary>
/// OccipLabConnectorSetup.exe's own bootstrapper application. WiX 5 starts it as a separate process and talks to it over a pipe;
/// <see cref="ManagedBootstrapperApplication.Run"/> is the hand-over (no STAThread here: it joins the multithreaded apartment itself, and the window gets its own thread). It runs unelevated: only the engine's elevated process runs the MSI.
/// </summary>
internal static class Program
{
    private static void Main()
    {
        ManagedBootstrapperApplication.Run(new SetupApplication());
    }
}
