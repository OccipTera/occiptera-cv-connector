using OccipLab.Connector.Paths;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Service;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>install</c> (Q35): creates the data folders with their access lists, registers the Windows service for the path of the
/// running executable and starts it. It needs administrator rights; without them it says how to run it elevated and exits 4.
/// Linux: systemd is not supported yet.
/// </summary>
public sealed class InstallCommand(Func<IPaths>? paths = null, Func<IServiceInstaller>? installer = null, Action<IPaths>? prepare = null) : Command
{
    private readonly Func<IPaths> _paths = paths ?? (() => ConnectorPaths.ForThisMachine());
    private readonly Func<IServiceInstaller> _installer = installer ?? (() => new ScServiceInstaller());
    private readonly Action<IPaths> _prepare = prepare ?? (p =>
    {
        if (OperatingSystem.IsWindows())
        {
            DataFolderSecurity.Apply(p, DataFolderSecurity.ServiceSid(ScCommands.ServiceName));
        }
    });

    public override string Name => "install";

    public override string Usage => "occiplab-connector install";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            context.Error("systemd is not supported yet");
            return ExitCodes.Failed;
        }

        // The folders and their access lists come first, so the service finds them ready whatever it does.
        // A folder that is not safe to use (a link, or owned by someone else) stops the install before the service is registered.
        var paths = _paths();
        try
        {
            _prepare(paths);
        }
        catch (DataFolderRefusedException ex)
        {
            context.Error(ex.Message);
            return ExitCodes.Failed;
        }

        var installer = _installer();
        try
        {
            await installer.InstallAsync(Environment.ProcessPath ?? throw new InvalidOperationException("the executable's path is not known"), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ServiceInstallException ex) when (ex.Message.Contains("administrator", StringComparison.OrdinalIgnoreCase))
        {
            context.Error(ex.Message);
            return ExitCodes.NeedsAdministrator;
        }
        catch (ServiceInstallException ex)
        {
            context.Error(ex.Message);
            return ExitCodes.Failed;
        }

        var started = await installer.StartAsync(cancellationToken).ConfigureAwait(false);
        context.Write(started
            ? "The service is registered and running."
            : "The service is registered but did not start; it starts at the next boot, or start it with: sc start " + ScCommands.ServiceName);
        context.Write($"Its data lives in {paths.Data}.");
        return ExitCodes.Ok;
    }
}

/// <summary>
/// <c>uninstall [--remove-data]</c> (Q35, Q33): stops and removes the service. Without the flag it never deletes the data
/// folder (an upgrade keeps it) and says where it is; with it (the installer's uninstall) everything but the logs is removed.
/// </summary>
public sealed class UninstallCommand : Command
{
    public override string Name => "uninstall";

    public override string Usage => "occiplab-connector uninstall [--remove-data]";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            context.Error("systemd is not supported yet");
            return ExitCodes.Failed;
        }

        var installer = new ScServiceInstaller();
        try
        {
            await installer.UninstallAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceInstallException ex) when (ex.Message.Contains("administrator", StringComparison.OrdinalIgnoreCase))
        {
            context.Error(ex.Message);
            return ExitCodes.NeedsAdministrator;
        }
        catch (ServiceInstallException ex)
        {
            context.Error(ex.Message);
            return ExitCodes.Failed;
        }

        var paths = ConnectorPaths.ForThisMachine();
        context.Write("The service is removed.");
        if (ParsedArgs.Parse(context.Args).Has("remove-data"))
        {
            var skipped = DataFolderCleaner.RemoveAllButLogs(paths);
            context.Write(skipped == 0
                ? $"The data is removed; the logs stay in {paths.Logs}."
                : $"The data is removed except {skipped} item(s) still in use; the logs stay in {paths.Logs}.");
            return ExitCodes.Ok;
        }

        context.Write($"Its data stays in {paths.Data}; remove that folder when you want the data gone.");
        return ExitCodes.Ok;
    }
}
