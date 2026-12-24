using OccipLab.Connector.Presentation.Setup;
using WixToolset.BootstrapperApplicationApi;

namespace OccipLab.Connector.Setup;

/// <summary>How much of a window the person asked for: <c>/quiet</c> none, <c>/passive</c> progress only, otherwise the whole interface.</summary>
public enum SetupDisplay
{
    Full,
    Passive,
    Quiet,
}

/// <summary>What the command line asked for: install (the default), <c>/repair</c>, <c>/uninstall</c> or <c>/?</c>.</summary>
public enum SetupRequest
{
    Install,
    Repair,
    Uninstall,

    /// <summary><c>/?</c>: say how to use the command line and end; nothing is detected or changed.</summary>
    Help,

    /// <summary>An action this setup does not offer (<c>/layout</c>, cache only, a package update): it ends at once with an error and changes nothing.</summary>
    Unsupported,
}

/// <summary>The command line's decisions, in the setup program's own words (no engine types leave <see cref="WixMapping"/>).</summary>
internal sealed record SetupMode(SetupDisplay Display, SetupRequest Request)
{
    /// <summary>Nobody is asked anything: setup plans and applies by itself and ends with the engine's exit code.</summary>
    public bool Unattended => Display != SetupDisplay.Full;

    /// <summary>A window is shown (the full interface, or the progress-only one).</summary>
    public bool ShowsWindow => Display != SetupDisplay.Quiet;
}

/// <summary>What <c>/?</c> says: the switches setup understands (the engine's own, which this program honours).</summary>
internal static class SetupUsage
{
    public const string Title = "OccipLab Connector Setup";

    public const string Text =
        "OccipLabConnectorSetup.exe [/quiet | /passive] [/repair | /uninstall] [/log <file>]\n\n"
        + "/quiet: no window. Installs, updates, repairs or removes, and ends with the exit code.\n"
        + "/passive: a window with the progress only.\n"
        + "/repair: puts back any missing files.\n"
        + "/uninstall: removes the connector (its logs are kept).\n"
        + "/log <file>: writes the setup log to this file.";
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
        LaunchAction.Help => SetupRequest.Help,
        LaunchAction.Install or LaunchAction.Modify => SetupRequest.Install,
        _ => SetupRequest.Unsupported,
    };

    /// <summary>The engine action that carries out what the view model is showing.</summary>
    public static LaunchAction Action(SetupOperation operation) => operation switch
    {
        SetupOperation.Uninstall => LaunchAction.Uninstall,
        SetupOperation.Repair => LaunchAction.Repair,
        _ => LaunchAction.Install,
    };
}
