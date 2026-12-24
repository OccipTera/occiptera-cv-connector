using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Config;
using OccipLab.Connector.Cli.Legacy;
using OccipLab.Connector.Doctor;
using OccipLab.Connector.Gpu;
using OccipLab.Connector.Http;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Storage;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>doctor [--json]</c> (Q35): the checks of 04 section 2, in order, each with a fix, run without the service: the command
/// reads the config and calls the API directly. The exit code is 0 only if everything passes. With no release key built in,
/// the bundle check fails and says so, because no bundle can be trusted yet.
/// </summary>
public sealed class DoctorCommand : Command
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public override string Name => "doctor";

    public override string Usage => "occiplab-connector doctor [--json]";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var args = ParsedArgs.Parse(context.Args);
        var json = args.Has("json");

        var paths = context.Paths;
        var configStore = new JsonConfigStore(paths);
        var secrets = SecretStoreFactory.Create(paths);
        var probe = new NvidiaSmiProbe(new Host.ProcessCommandRunner());
        var version = PairCommand.Version();

        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var url = string.IsNullOrWhiteSpace(config.ApiBaseUrl) ? Defaults.ApiBaseUrl : config.ApiBaseUrl;
        if (ApiUrlPolicy.MustNotBeUsed(url, dev: args.Has("dev")))
        {
            // The checks reach the API: with no real address they would only fail with a DNS error, so say what is wrong instead.
            context.Error(ApiUrlPolicy.NoAddressMessage);
            return ExitCodes.Failed;
        }

        using var http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var api = new ConnectorApiClient(new Uri(url), http, secrets, new Host.RealClock());

        var runner = new DoctorRunner(
            probe,
            api,
            secrets,
            configStore,
            version,
            FreeSpaceBytes,
            async (role, bundleVersion) =>
            {
                // The manifest is not kept on disk, so "present" means "the server still lists it and this connector can trust
                // it": with no release key built in, no bundle can be trusted, and the check says exactly that.
                if (Host.TrustedKeys.FromEmbedded().Count == 0)
                {
                    return false;
                }

                var links = await api.GetBundleAsync(role, PlatformName(), cancellationToken).ConfigureAwait(false);
                return links is not null && string.Equals(links.Version, bundleVersion, StringComparison.Ordinal);
            },
            selfTest: null);

        var checks = await runner.RunAllAsync(cancellationToken).ConfigureAwait(false);

        if (json)
        {
            context.Write(JsonSerializer.Serialize(
                checks.Select(c => new CheckResult(c.Name, c.Passed, c.Fix)).ToList(),
                Indented));
        }
        else
        {
            foreach (var check in checks)
            {
                context.Write((check.Passed ? "ok      " : "failed  ") + check.Name);
                if (!check.Passed && check.Fix is not null)
                {
                    context.Write("        fix: " + check.Fix);
                }
            }

            // Not a pass or fail: without it only the external model families run in the cloud instead (#311).
            if (OperatingSystem.IsWindows())
            {
                context.Write(RunnerSandboxProbe.Describe(RunnerSandboxProbe.IsAvailable()));
                if (LegacyLeftover.Describe() is { } leftover)
                {
                    context.Write(leftover);
                }
            }
        }

        return DoctorRunner.ExitCode(checks);
    }

    private static Task<long> FreeSpaceBytes(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(folder);
            if (root is null || root.Length == 0)
            {
                return Task.FromResult(0L);
            }

            return Task.FromResult(new DriveInfo(root).AvailableFreeSpace);
        }
        catch (Exception)
        {
            return Task.FromResult(0L);
        }
    }

    private static string PlatformName() =>
        OperatingSystem.IsWindows()
            ? (Environment.Is64BitOperatingSystem ? "win-x64" : "win-x86")
            : (Environment.Is64BitOperatingSystem ? "linux-x64" : "linux-x86");
}
