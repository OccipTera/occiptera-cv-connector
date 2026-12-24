namespace OccipLab.Connector.Presentation.Setup;

/// <summary>What the bootstrapper is doing: the step the progress page turns into words.</summary>
public enum SetupStep
{
    Preparing,
    Installing,
    ConfiguringService,
    Removing,
    Finishing,
}

/// <summary>What the bootstrapper knows when setup.exe starts: the installed version, this version and the request.</summary>
public sealed record SetupStart(
    string? InstalledVersion,
    string ThisVersion,
    bool IsNewerInstalled,
    bool IsUninstallRequest,
    bool IsRepairRequest,
    string DefaultFolder);

/// <summary>One progress event from the bootstrapper: how far and in which step.</summary>
public sealed record SetupProgress(int Percent, SetupStep Step);

/// <summary>The bootstrapper's result: the Windows Installer error code (0 is success), a cancel and the log path.</summary>
public sealed record SetupResult(int ErrorCode, bool Cancelled, string? LogPath);

/// <summary>The checks the tray reports after setup, for the finished page's three rows.</summary>
public sealed record FinishChecks(bool ServiceAnswers, bool StartsWithWindows, string? GpuName, string? DriverVersion);
