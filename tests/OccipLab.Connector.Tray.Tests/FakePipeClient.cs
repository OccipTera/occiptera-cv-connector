using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// The service as the tray sees it: a test sets the status and records the operations the tray asks it to do. The tray never
/// reads the secret store or the config's secret parts; everything goes through this interface (04 section 2a, 06 section 2
/// rule 7).
/// </summary>
public sealed class FakePipeClient : IConnectorPipeClient
{
    public StatusDto Status { get; set; } = new(
        ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null,
        [new GpuStatus("GeForce RTX 3090", 24576, 21504)], null, null, null, "0.1.0");

    public List<string> Calls { get; } = [];

    public PairOutcome PairResult { get; set; } = new(true, null, "Desk PC");

    public IReadOnlyList<CheckResult> Checks { get; set; } =
    [
        new CheckResult("NVIDIA driver 581.15", true, null),
        new CheckResult("OccipLab server reachable", true, null),
    ];

    public string LogsFolder { get; set; } = @"C:\ProgramData\OccipLabConnector\logs";

    /// <summary>When set, every call throws it: the pipe is not there.</summary>
    public Exception? FailWith { get; set; }

    private void Check()
    {
        if (FailWith is { } ex)
        {
            throw ex;
        }
    }

    /// <summary>When set, the status call waits for it before it answers (or throws): the service has not answered yet.</summary>
    public Task? HoldStatus { get; set; }

    public async Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        Calls.Add("status");
        if (HoldStatus is { } hold)
        {
            await hold;
        }

        Check();
        return Status;
    }

    /// <summary>When set, a pause call waits for it before it answers: the service is slow to take the pause.</summary>
    public Task? HoldPause { get; set; }

    public async Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken)
    {
        Calls.Add(until is null ? "pause" : $"pause:{until:O}");
        if (HoldPause is { } hold)
        {
            await hold;
        }

        Check();
    }

    public Task ResumeAsync(CancellationToken cancellationToken)
    {
        Calls.Add("resume");
        Check();
        return Task.CompletedTask;
    }

    public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken)
    {
        Calls.Add("stop");
        Check();
        return Task.FromResult(Status.CurrentRun is not null);
    }

    /// <summary>What <see cref="StopRunAsync"/> answers.</summary>
    public bool StopRunResult { get; set; } = true;

    public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken)
    {
        Calls.Add($"stopRun:{attemptId}:{(force ? "force" : "stop")}");
        Check();
        return Task.FromResult(StopRunResult);
    }

    public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken)
    {
        Calls.Add($"gpu:{uuid}:{(enabled ? "on" : "off")}");
        Check();
        return Task.CompletedTask;
    }

    public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) => Record($"runtimeDownload:{role}");

    public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) => Record($"runtimePause:{role}");

    public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) => Record($"runtimeResume:{role}");

    public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) => Record($"runtimeStop:{role}");

    private Task Record(string call)
    {
        Calls.Add(call);
        Check();
        return Task.CompletedTask;
    }

    public Task<PairOutcome> PairAsync(string code, string machineName, CancellationToken cancellationToken)
    {
        Calls.Add($"pair:{code}:{machineName}");
        Check();
        return Task.FromResult(PairResult);
    }

    public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken)
    {
        Calls.Add("checks");
        Check();
        return Task.FromResult(Checks);
    }

    public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken)
    {
        Calls.Add("logs");
        Check();
        return Task.FromResult(LogsFolder);
    }

    public Task ShutdownAsync(CancellationToken cancellationToken)
    {
        Calls.Add("shutdown");
        Check();
        return Task.CompletedTask;
    }
}
