namespace OccipLab.Connector.Cli;

/// <summary>The exit codes of the command line (Q35): 0 ok, 1 a failed check or operation, 2 wrong usage, 3 service not reachable, 4 needs administrator rights.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int BadUsage = 2;
    public const int ServiceNotRunning = 3;
    public const int NeedsAdministrator = 4;
}
