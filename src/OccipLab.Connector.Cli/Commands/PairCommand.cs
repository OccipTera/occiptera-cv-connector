using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Config;
using OccipLab.Connector.Http;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Storage;

namespace OccipLab.Connector.Cli.Commands;

/// <summary>
/// <c>pair &lt;code&gt; [--name &lt;name&gt;] [--dev [--api &lt;url&gt;]]</c> (Q35): pairs the machine with its account, always with the API address built into this copy;
/// <c>--api</c> names another address only with <c>--dev</c>. When the service is
/// running the pairing goes through the control pipe (one code path, 04 section 2a); otherwise the command does it directly,
/// which is how a machine is paired before it has a service. The credential is stored in the secret store and never printed.
/// </summary>
public sealed class PairCommand : Command
{
    public override string Name => "pair";

    public override string Usage => "occiplab-connector pair <code> [--name \"Desk PC\"] [--dev [--api https://…]]";

    public override async Task<int> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var args = ParsedArgs.Parse(context.Args);
        if (args.Positional.Count != 1)
        {
            throw new UsageException("the pairing code is missing");
        }

        var code = PairCode.Normalize(args.Positional[0]);
        var dev = args.Has("dev");
        var url = ApiUrlPolicy.ResolvePairUrl(args.Get("api"), dev);
        var name = string.IsNullOrWhiteSpace(args.Get("name"))
            ? Environment.MachineName
            : args.Get("name")!.Trim();

        // The running service pairs through the pipe, so the tray and the command line share one code path.
        var pipe = await PipeClient.CallAsync(Operations.Pair, new { code, name, api = dev && !string.IsNullOrWhiteSpace(args.Get("api")) ? url : null }, cancellationToken)
            .ConfigureAwait(false);
        if (pipe.ServicePresent)
        {
            if (!pipe.Ok)
            {
                context.Error(pipe.Error ?? "The pairing failed.");
                return ExitCodes.Failed;
            }

            // The pipe answered, which says nothing about the pairing: its outcome is in the data (a wrong or used code is an answer, not an error).
            var outcome = pipe.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } data
                ? data.Deserialize<PairOutcome>(PipeJson.Options)
                : null;
            if (outcome is null)
            {
                context.Error("The service's answer is not understood.");
                return ExitCodes.Failed;
            }

            if (!outcome.Ok)
            {
                context.Error(string.IsNullOrWhiteSpace(outcome.Message) ? "The pairing failed." : outcome.Message);
                return ExitCodes.Failed;
            }

            context.Write($"Paired as {outcome.AccountName ?? name}.");
            return ExitCodes.Ok;
        }

        context.Error(PipeClient.NotRunningMessage);
        context.Error("Pairing directly, because the service is not running.");
        return await PairDirectlyAsync(context, url, code, name, dev, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> PairDirectlyAsync(
        CommandContext context, string url, string code, string name, bool dev, CancellationToken cancellationToken)
    {
        var configStore = new JsonConfigStore(context.Paths);
        var secrets = SecretStoreFactory.Create(context.Paths);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var api = new ConnectorApiClient(new Uri(url), http, secrets, new Host.RealClock());
        return await PairDirectlyAsync(context, api, secrets, configStore, code, name, dev, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The direct pairing against the given parts (a seam for tests): nothing is saved unless the address the server names passes the pairing pin.</summary>
    internal static async Task<int> PairDirectlyAsync(
        CommandContext context, IConnectorApi api, ISecretStore secrets, IConfigStore configStore,
        string code, string name, bool dev, CancellationToken cancellationToken, string? baked = null)
    {
        try
        {
            var response = await api.PairAsync(
                new PairRequest(code, new MachineInfo(name, "windows", "", "x64", Version())), cancellationToken)
                .ConfigureAwait(false);
            try
            {
                ApiUrlPolicy.EnforcePairTarget(response.ApiBaseUrl, dev, baked);
            }
            catch (UsageException)
            {
                context.Error(Host.PairFailure.ServerAddressRefused);
                return ExitCodes.Failed;
            }

            await secrets.SaveCredentialAsync(response.Credential, cancellationToken).ConfigureAwait(false);
            var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            await configStore.SaveAsync(
                config with { ApiBaseUrl = response.ApiBaseUrl, MachineName = name, WebUrl = WebAddress.OrNull(response.WebUrl) ?? config.WebUrl }, cancellationToken)
                .ConfigureAwait(false);
            context.Write($"Paired as {name}.");
            return ExitCodes.Ok;
        }
        catch (ConnectorApiException)
        {
            context.Error("The pairing was not accepted: the code may be wrong or expired.");
            return ExitCodes.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            context.Error("The API could not be reached; check the address, the network and the proxy setting.");
            return ExitCodes.Failed;
        }
    }

    internal static string Version() =>
        typeof(PairCommand).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
}
