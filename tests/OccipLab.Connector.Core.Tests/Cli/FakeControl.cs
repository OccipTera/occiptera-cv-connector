using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>The service as the command line sees it: a test sets the status and records the operations it is asked to do.</summary>
public sealed class FakeControl : IConnectorControl
{
    public StatusDto Status { get; set; } = new(
        ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null,
        [new GpuStatus("GeForce RTX 3090", 24576, 21000)], null, null, null, "0.1.0");

    public List<string> Calls { get; } = [];

    public string? PairMessage { get; set; }

    public Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        Calls.Add("status");
        return Task.FromResult(Status);
    }

    public Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken)
    {
        Calls.Add("pause");
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken)
    {
        Calls.Add("resume");
        return Task.CompletedTask;
    }

    public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken)
    {
        Calls.Add("stop");
        return Task.FromResult(Status.CurrentRun is not null);
    }

    public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken)
    {
        Calls.Add($"stopRun:{attemptId}:{force}");
        return Task.FromResult(true);
    }

    public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken)
    {
        Calls.Add($"setGpuEnabled:{uuid}:{enabled}");
        return Task.CompletedTask;
    }

    public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) => Record("runtimeDownload", role);

    public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) => Record("runtimePause", role);

    public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) => Record("runtimeResume", role);

    public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) => Record("runtimeStop", role);

    private Task Record(string call, string role)
    {
        Calls.Add($"{call}:{role}");
        return Task.CompletedTask;
    }

    public Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken)
    {
        Calls.Add($"pair:{code}:{machineName}");
        return Task.FromResult(new PairOutcome(PairMessage is null, PairMessage, machineName));
    }

    /// <summary>What the next unpair answers; null is a clean unpairing.</summary>
    public UnpairOutcome? UnpairOutcome { get; set; }

    public Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken)
    {
        Calls.Add("unpair");
        return Task.FromResult(UnpairOutcome ?? new UnpairOutcome(true, "The machine is unpaired; its credential is gone."));
    }

    public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken)
    {
        Calls.Add("checks");
        return Task.FromResult<IReadOnlyList<CheckResult>>([new CheckResult("the NVIDIA driver", true, null)]);
    }

    public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken)
    {
        Calls.Add("logs");
        return Task.FromResult(@"C:\ProgramData\OccipLabConnector\logs");
    }

    public Task ShutdownAsync(CancellationToken cancellationToken)
    {
        Calls.Add("shutdown");
        return Task.CompletedTask;
    }
}
