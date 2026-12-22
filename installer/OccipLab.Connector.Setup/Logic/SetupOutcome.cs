using OccipLab.Connector.Presentation.Setup;

namespace OccipLab.Connector.Setup;

/// <summary>Turns the engine's results (HRESULTs) into the Windows Installer codes the pages show and the exit code the command line gets.</summary>
internal static class SetupOutcome
{
    public const int UserExit = 1602;
    public const int InstallFailure = 1603;
    public const int NewerVersionInstalled = 1638;
    public const int RebootRequired = 3010;

    /// <summary>Windows Installer's "invalid command line argument": for an action this setup does not offer.</summary>
    public const int InvalidCommandLine = 1639;

    private const int AbortHResult = unchecked((int)0x80004004);
    private const uint Win32Facility = 0x80070000;

    /// <summary>
    /// The error number a person can look up: the Win32 code inside a Win32 HRESULT (0x80070643 is 1603), and 1603 for any other failure (the
    /// engine's own HRESULT is in the log). 0 and the "success" HRESULTs are 0.
    /// </summary>
    public static int ErrorCode(int hresult)
    {
        if (hresult >= 0)
        {
            return 0;
        }

        var raw = unchecked((uint)hresult);
        return (raw & 0xFFFF0000) == Win32Facility ? (int)(raw & 0xFFFF) : InstallFailure;
    }

    /// <summary>True for a cancel: the person's own (the bootstrapper asked the engine to stop), the engine's abort, or the installer's "user exit".</summary>
    public static bool IsCancel(int hresult, bool cancelRequested) =>
        cancelRequested || hresult == AbortHResult || ErrorCode(hresult) == UserExit;

    public static SetupResult Result(int hresult, bool cancelRequested, string? logPath)
    {
        var cancelled = IsCancel(hresult, cancelRequested);
        return new SetupResult(cancelled ? UserExit : ErrorCode(hresult), cancelled, logPath);
    }

    /// <summary>The process's exit code: the engine's (0, a Windows Installer error, 1602 for a cancel, 3010 when Windows must restart).</summary>
    public static int ExitCode(SetupResult result, bool restartRequired) =>
        result.ErrorCode == 0 && restartRequired ? RebootRequired : result.ErrorCode;
}

/// <summary>Follows the install's steps for the progress page from what the engine and the MSI report.</summary>
internal sealed class StepTracker
{
    // The MSI's own action names (Product.wxs): the files, then the connector's setup command (the service), then the end.
    private static readonly (string Name, SetupStep Step)[] Actions =
    [
        ("InstallConnector", SetupStep.ConfiguringService),
        ("UninstallConnectorAndData", SetupStep.ConfiguringService),
        ("UninstallConnector", SetupStep.ConfiguringService),
        ("UnpairBestEffort", SetupStep.ConfiguringService),
        ("InstallFiles", SetupStep.Installing),
        ("RemoveFiles", SetupStep.Removing),
        ("InstallFinalize", SetupStep.Finishing),
    ];

    private readonly SetupOperation _operation;

    public StepTracker(SetupOperation operation)
    {
        _operation = operation;
        Current = SetupStep.Preparing;
    }

    public SetupStep Current { get; private set; }

    /// <summary>The engine started caching the bundle's payloads: still preparing.</summary>
    public void Caching() => Current = SetupStep.Preparing;

    /// <summary>The engine started executing the package.</summary>
    public void Executing() =>
        Current = _operation == SetupOperation.Uninstall ? SetupStep.Removing : SetupStep.Installing;

    /// <summary>A message of the MSI (an action starting names it); anything that names none of ours leaves the step as it is.</summary>
    public void Message(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (var (name, step) in Actions)
        {
            if (text.Contains(name, StringComparison.Ordinal))
            {
                Current = step;
                return;
            }
        }
    }
}
