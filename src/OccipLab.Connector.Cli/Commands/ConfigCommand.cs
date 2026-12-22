using OccipLab.Connector.Config;
using OccipLab.Connector.Gpu;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>config set &lt;key&gt; &lt;value&gt;</c> and <c>config get &lt;key&gt;</c> (Q35): the settings of 04 section 2, validated by the
/// config setter. The command works without the service; while the service runs, a <c>set</c> takes effect on its next start,
/// and the command says so.
/// </summary>
public sealed class ConfigCommand : Command
{
    public override string Name => "config";

    public override string Usage => "occiplab-connector config set <key> <value> | occiplab-connector config get <key>";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var args = ParsedArgs.Parse(context.Args);
        if (args.Positional.Count == 0)
        {
            throw new UsageException("give a sub-command: set or get");
        }

        var action = args.Positional[0];
        var store = new JsonConfigStore(context.Paths);

        switch (action)
        {
            case "set":
            {
                if (args.Positional.Count != 3)
                {
                    throw new UsageException("config set needs a key and a value");
                }

                var probe = new NvidiaSmiProbe(new Host.ProcessCommandRunner());
                var setter = new ConfigSetter(store, probe);
                try
                {
                    await setter.SetAsync(args.Positional[1], args.Positional[2], cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ConfigSettingException ex)
                {
                    context.Error(ex.Message);
                    return ExitCodes.Failed;
                }

                context.Write($"The setting {args.Positional[1]} is now {args.Positional[2]}.");
                context.Write("If the connector service is running, the change takes effect on its next start.");
                return ExitCodes.Ok;
            }

            case "get":
            {
                if (args.Positional.Count != 2)
                {
                    throw new UsageException("config get needs a key");
                }

                var config = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
                var value = SettingValue(args.Positional[1], config);
                if (value is null)
                {
                    context.Error($"the setting '{args.Positional[1]}' is not known; the settings are: {string.Join(", ", ConfigSetter.KnownKeys)}");
                    return ExitCodes.Failed;
                }

                context.Write(value);
                return ExitCodes.Ok;
            }

            default:
                throw new UsageException("the sub-command is set or get");
        }
    }

    private static string? SettingValue(string key, ConnectorConfig config) => key switch
    {
        "gpu.allow" => string.Join(", ", config.AllowedGpuUuids),
        "gpu.disabled" => string.Join(", ", config.DisabledGpuUuids),
        "gpu.minFreeVramMb" => config.MinFreeVramMb.ToString(),
        "workloads" => string.Join(", ", config.Workloads),
        "concurrency" => config.Concurrency.ToString(),
        "scratchDir" => config.ScratchDir,
        "cache.maxGb" => config.CacheMaxGb.ToString(),
        "power.allowOnBattery" => config.PowerAllowOnBattery ? "true" : "false",
        "proxy" => config.Proxy ?? string.Empty,
        "runtime" => config.Runtime,
        _ => null,
    };
}
