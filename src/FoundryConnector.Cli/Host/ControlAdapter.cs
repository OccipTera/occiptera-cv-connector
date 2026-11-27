using FoundryConnector.Api;
using FoundryConnector.Config;
using FoundryConnector.Doctor;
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
    string logsFolder) : IConnectorControl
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
            Gpus: gpus.Select(g => new GpuStatus(g.Name, g.VramMb, g.FreeVramMb)).ToList(),
            CurrentRun: snapshot.CurrentRun is { } run ? new CurrentRunStatus(run.JobId, run.Kind, 0) : null,
            Preparing: null,
            Attention: snapshot.LastError,
            ConnectorVersion: version);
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

    public async Task<PairOutcome> PairAsync(string code, string machineName, CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var response = await api.PairAsync(
            new PairRequest(code, new MachineInfo(machineName, "windows", "", "x64", version)), cancellationToken)
            .ConfigureAwait(false);

        // The credential goes to the secret store and nowhere else; the answer names the machine, never the credential.
        await secrets.SaveCredentialAsync(response.Credential, cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(
            config with { ApiBaseUrl = response.ApiBaseUrl, MachineName = machineName }, cancellationToken)
            .ConfigureAwait(false);

        return new PairOutcome(true, $"Paired as {machineName}", machineName);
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
