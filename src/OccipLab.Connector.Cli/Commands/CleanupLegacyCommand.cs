using System.Runtime.Versioning;
using System.Security.Principal;
using OccipLab.Connector.Cli.Legacy;
using OccipLab.Connector.Http;
using OccipLab.Connector.Legacy;
using OccipLab.Connector.Paths;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>cleanup-legacy</c>: after a successful install, revokes the earlier install's machine credential (best effort) and removes its data folder
/// completely. It takes no argument: the folder is fixed and the address is the one built into this program. It needs administrator rights and
/// touches nothing without them. The installer runs it as a commit-phase action; running it again is safe.
/// </summary>
public sealed class CleanupLegacyCommand : Command
{
    public override string Name => "cleanup-legacy";

    public override string Usage => "occiplab-connector cleanup-legacy";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (context.Args.Length != 0)
        {
            throw new UsageException("this command takes no arguments");
        }

        if (!OperatingSystem.IsWindows())
        {
            context.Error("There is no earlier install on this operating system.");
            return ExitCodes.Failed;
        }

        return await CleanupAsync(context, cancellationToken).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private static Task<int> CleanupAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var serviceSid = DataFolderSecurity.ServiceSid(LegacyInstall.ServiceName);
        var cleanup = new LegacyCleanup(
            LegacyInstall.DataRoot(),
            Defaults.ApiBaseUrl,
            CreateApi,
            new LegacyDpapiProtector(),
            path => DataFolderSecurity.IsRootOwnerTrusted(path, serviceSid),
            path => DataFolderSecurity.InspectTreeForRemoval(path, serviceSid),
            IsAdministrator,
            context.Write);
        return cleanup.RunAsync(cancellationToken);
    }

    private static ConnectorApiClient CreateApi(Uri address, OccipLab.Connector.Platform.ISecretStore secrets)
    {
        // No redirects: the credential goes only to the built-in address.
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        return new ConnectorApiClient(address, http, secrets, new Host.RealClock());
    }

    private static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
