using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OccipLab.Connector.Service;
using CliHostOptions = OccipLab.Connector.Cli.Host.HostOptions;
using ConnectorHost = OccipLab.Connector.Cli.Host.ConnectorHost;
using HostStartException = OccipLab.Connector.Cli.Host.HostStartException;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>run [--service] [--dev] [--api &lt;url&gt;] [--trusted-key-file &lt;path&gt;]</c> (Q35): runs the service loop. Without
/// <c>--service</c> it runs in the foreground and stops on Ctrl+C; with it, it runs as a Windows service (what the installed
/// service starts). <c>--dev</c> is announced on every start and allows a local API and a user-supplied key file.
/// </summary>
public sealed class RunCommand : Command
{
    public override string Name => "run";

    public override string Usage =>
        "occiplab-connector run [--service] [--dev] [--api https://…] [--trusted-key-file <path>]";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var args = ParsedArgs.Parse(context.Args);
        if (args.Positional.Count > 0)
        {
            throw new UsageException("run takes no arguments, only options");
        }

        var options = new CliHostOptions(
            AsService: args.Has("service"),
            Development: args.Has("dev"),
            ApiUrl: args.Get("api"),
            TrustedKeyFile: args.Get("trusted-key-file"),
            Paths: null,
            Metrics: null);

        ConnectorHost host;
        try
        {
            host = await ConnectorHost.CreateAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (HostStartException ex)
        {
            context.Error(ex.Message);
            return ExitCodes.Failed;
        }

        if (options.AsService && !OperatingSystem.IsWindows())
        {
            context.Error("systemd is not supported yet");
            await host.DisposeAsync().ConfigureAwait(false);
            return ExitCodes.Failed;
        }

        try
        {
            if (options.AsService)
            {
                await RunAsServiceAsync(host, context).ConfigureAwait(false);
            }
            else
            {
                await host.RunAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C: the stop is clean.
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }

        return ExitCodes.Ok;
    }

    private static async Task RunAsServiceAsync(ConnectorHost host, CommandContext context)
    {
        using var hostBuilder = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWindowsService(options => options.ServiceName = ScCommands.ServiceName)
            .Build();

        var stopping = new CancellationTokenSource();
        var lifetime = hostBuilder.Services.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Register(() => stopping.Cancel());

        // The host can end on its own (the tray's Exit): the service then leaves with a clean stop, which the service manager does not restart.
        var runTask = host.RunAsync(stopping.Token).ContinueWith(
            t =>
            {
                lifetime.StopApplication();
                return t;
            },
            TaskScheduler.Default).Unwrap();
        await hostBuilder.RunAsync(CancellationToken.None).ConfigureAwait(false);
        await runTask.ConfigureAwait(false);
        context.Write("The service has stopped.");
    }
}
