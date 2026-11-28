using FoundryConnector.Api;
using FoundryConnector.Config;
using FoundryConnector.Doctor;
using FoundryConnector.Http;
using FoundryConnector.Ipc;
using FoundryConnector.Platform;
using FoundryConnector.Workloop;

namespace FoundryConnector.Cli.Host;

/// <summary>
/// The service's end of the control pipe (Q35): what the tray and the command line ask of the running service, answered from the
/// work loop, the config and the machine. Nothing that goes out can hold a credential: the pair answer names the machine, never
/// the credential, and the status is the loop's snapshot plus the machine's GPUs.
/// </summary>
public sealed class ControlAdapter(
    WorkLoop loop,
    IConnectorApi api,
    IConfigStore configStore,
    ISecretStore secrets,
    IGpuProbe probe,
    string version,
    DoctorRunner checks,
    string logsFolder,
    ApiAddress address,
    bool development,
    ILog? log = null) : IConnectorControl
{
    public async Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var gpus = await probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = loop.Snapshot;
        var credential = await secrets.LoadCredentialAsync(cancellationToken).ConfigureAwait(false);
        var paired = credential is not null && !credential.Value.IsEmpty;

        // The loop's snapshot says NotPaired until its first tick; a paired machine that has not ticked yet is simply idle.
        var state = snapshot.State == LoopState.NotPaired && paired ? LoopState.Idle : snapshot.State;

        return new StatusDto(
            State: state switch
            {
                LoopState.NotPaired => ConnectorState.NotPaired,
                LoopState.Idle => ConnectorState.Idle,
                LoopState.Preparing => ConnectorState.Preparing,
                LoopState.Busy => ConnectorState.Busy,
                LoopState.Paused => ConnectorState.Paused,
                _ => ConnectorState.NeedsAttention,
            },
            MachineName: config.MachineName,
            AccountName: paired ? config.MachineName : null,
            Paired: paired,
            Paused: config.Paused,
            PausedUntil: null,
            Gpus: gpus.Select(g => new GpuStatus(g.Name, g.VramMb, g.FreeVramMb, string.IsNullOrWhiteSpace(g.Driver) ? null : g.Driver)).ToList(),
            CurrentRun: snapshot.CurrentRun is { } run ? new CurrentRunStatus(run.JobId, run.Kind, 0) : null,
            Preparing: null,
            Attention: snapshot.LastError,
            ConnectorVersion: version,
            WebUrl: config.WebUrl);
    }

    public async Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(config with { Paused = true }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ResumeAsync(CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(config with { Paused = false }, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken)
    {
        var running = loop.Snapshot.CurrentRun is not null;
        loop.StopCurrentRun();
        return Task.FromResult(running);
    }

    public async Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var previous = address.Current;
        if (apiBaseUrl is not null)
        {
            // An unpaired service has no address of its own: the one given is checked by the same rules a start is (https, not this computer,
            // unless the service runs in development mode), then used for this pairing.
            try
            {
                address.Current = new Uri(ApiUrlPolicy.Enforce(apiBaseUrl, development));
            }
            catch (UsageException ex)
            {
                return new PairOutcome(false, ex.Message, null);
            }
        }

        PairResponse response;
        try
        {
            response = await api.PairAsync(
                new PairRequest(code, new MachineInfo(machineName, "windows", "", "x64", version)), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ConnectorApiException ex)
        {
            address.Current = previous;
            log?.Warning($"the pairing failed ({ex.StatusCode} {ex.Code}): {Cause(ex)}");
            // The server's own answer, put in words for the person at the window; one message for a wrong, used or expired code (02 section 3).
            return new PairOutcome(false, PairFailure.Describe(ex), null);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            address.Current = previous;
            log?.Warning($"the pairing failed: {Cause(ex)}");
            return new PairOutcome(false, PairFailure.ServerUnreachable, null);
        }

        // From now on the connector talks to the address the server named.
        if (Uri.TryCreate(response.ApiBaseUrl, UriKind.Absolute, out var named))
        {
            address.Current = named;
        }

        // The credential goes to the secret store and nowhere else; the answer names the machine, never the credential.
        await secrets.SaveCredentialAsync(response.Credential, cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(
            config with { ApiBaseUrl = response.ApiBaseUrl, MachineName = machineName, WebUrl = WebAddress.OrNull(response.WebUrl) ?? config.WebUrl }, cancellationToken)
            .ConfigureAwait(false);

        return new PairOutcome(true, $"Paired as {machineName}", machineName);
    }

    /// <summary>The chain of exception types and messages, for the log: why a connection failed (a name that does not resolve, a certificate, a refused port).</summary>
    private static string Cause(Exception exception)
    {
        var parts = new List<string>();
        for (var e = exception; e is not null && parts.Count < 5; e = e.InnerException)
        {
            parts.Add($"{e.GetType().Name}: {e.Message}");
        }

        return string.Join(" <- ", parts);
    }

    public async Task UnpairAsync(CancellationToken cancellationToken)
    {
        // The API has no revocation route yet: the credential is deleted here, and the server's own revocation (the loop's
        // handling of a 401) deletes it on the next heartbeat as well.
        await secrets.DeleteCredentialAsync(cancellationToken).ConfigureAwait(false);
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(config with { ApiBaseUrl = string.Empty, MachineName = string.Empty }, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken)
    {
        var results = await checks.RunAllAsync(cancellationToken).ConfigureAwait(false);
        return results.Select(c => new CheckResult(c.Name, c.Passed, c.Fix)).ToList();
    }

    public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken) => Task.FromResult(logsFolder);
}

/// <summary>What a failed pairing says to the person, in words with the fix (04 section 2a). Nothing of the server's answer but its code is used.</summary>
public static class PairFailure
{
    public const string WrongOrExpiredCode =
        "That code did not work. It may have expired or been used already: make a new one in the web app.";

    public const string TooManyTries = "Too many tries. Wait a minute, then try again.";

    public const string UpdateRequired = "This connector is too old for the server. Update the connector, then try again.";

    public const string ServerUnreachable =
        "The Foundry server cannot be reached. Check the connection, and the proxy setting, then try again.";

    public const string Refused = "The server refused the pairing. Try again, and see the connector's log if it keeps happening.";

    public static string Describe(ConnectorApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception.Code == "connector.pairing_code_invalid")
        {
            return WrongOrExpiredCode;
        }

        // The client reports a connection that never reached the server as status 0 with this code: that is not a refusal.
        if (exception.Code == "http.unreachable")
        {
            return ServerUnreachable;
        }

        return exception.StatusCode switch
        {
            429 => TooManyTries,
            426 => UpdateRequired,
            _ => Refused,
        };
    }
}
