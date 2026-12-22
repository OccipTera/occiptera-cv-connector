namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// The command table (Q35): every command of the connector, one class each, looked up by name. The dispatcher is small and
/// hand-written on purpose: the commands are few and each is testable with fake streams.
/// </summary>
public static class Commands
{
    public static IReadOnlyList<Command> All { get; } =
    [
        new PairCommand(),
        new UnpairCommand(),
        new DoctorCommand(),
        new InstallCommand(),
        new UninstallCommand(),
        new RunCommand(),
        new StatusCommand(),
        new PauseCommand(),
        new ResumeCommand(),
        new StopCommand(),
        new LogsCommand(),
        new ConfigCommand(),
        new CleanupLegacyCommand(),
    ];

    public static Command? Find(string name) => All.FirstOrDefault(c => c.Name == name);
}
