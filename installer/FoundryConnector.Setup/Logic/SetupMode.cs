using FoundryConnector.Presentation.Setup;
using WixToolset.BootstrapperApplicationApi;

namespace FoundryConnector.Setup;

/// <summary>How much of a window the person asked for: <c>/quiet</c> none, <c>/passive</c> progress only, otherwise the whole interface.</summary>
public enum SetupDisplay
{
    Full,
    Passive,
    Quiet,
}

/// <summary>What the command line asked for: install (the default), <c>/repair</c> or <c>/uninstall</c>.</summary>
public enum SetupRequest
{
    Install,
    Repair,
    Uninstall,
}

/// <summary>The command line's decisions, in the setup program's own words (no engine types leave <see cref="WixMapping"/>).</summary>
internal sealed record SetupMode(SetupDisplay Display, SetupRequest Request)
{
    /// <summary>Nobody is asked anything: setup plans and applies by itself and ends with the engine's exit code.</summary>
    public bool Unattended => Display != SetupDisplay.Full;

    /// <summary>A window is shown (the full interface, or the progress-only one).</summary>
    public bool ShowsWindow => Display != SetupDisplay.Quiet;
}

/// <summary>The only place the engine's enumerations are turned into the setup program's own, so each mapping has a test.</summary>
internal static class WixMapping
{
    public static SetupDisplay Display(Display display) => display switch
    {
        WixToolset.BootstrapperApplicationApi.Display.Full => SetupDisplay.Full,
        WixToolset.BootstrapperApplicationApi.Display.Passive => SetupDisplay.Passive,
        _ => SetupDisplay.Quiet,
    };

    public static SetupRequest Request(LaunchAction action) => action switch
    {
        LaunchAction.Uninstall => SetupRequest.Uninstall,
        LaunchAction.Repair => SetupRequest.Repair,
        _ => SetupRequest.Install,
    };

    /// <summary>The engine action that carries out what the view model is showing.</summary>
    public static LaunchAction Action(SetupOperation operation) => operation switch
    {
        SetupOperation.Uninstall => LaunchAction.Uninstall,
        SetupOperation.Repair => LaunchAction.Repair,
        _ => LaunchAction.Install,
    };
}
