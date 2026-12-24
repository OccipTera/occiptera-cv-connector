using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// The window's operations from the tray's side: the client's request lines are fed to the service's own dispatcher (so a name or a shape
/// that does not match the pipe contract fails here), and the controller passes each operation on to the client.
/// </summary>
public sealed class WindowOperationsTests
{
    private const string Uuid = "GPU-11111111-2222-3333-4444-555555555555";
    private const string Attempt = "01J0000000000000000000ABCD";

    private sealed class RecordingControl : IConnectorControl
    {
        public List<string> Calls { get; } = [];

        public HashSet<string> Runs { get; } = [Attempt];

        public Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new StatusDto(ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.4.0"));

        public Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken) => Record($"pause:{until?.ToString("O") ?? "none"}");

        public Task ResumeAsync(CancellationToken cancellationToken) => Record("resume");

        public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken)
        {
            if (!Runs.Contains(attemptId))
            {
                throw new ControlRefusedException("That job is no longer running here.");
            }

            Calls.Add($"stopRun:{attemptId}:{force}");
            return Task.FromResult(true);
        }

        public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken) => Record($"gpu:{uuid}:{enabled}");

        public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) => Record($"download:{role}");

        public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) => Record($"pause-download:{role}");

        public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) => Record($"resume-download:{role}");

        public Task RuntimeStopAsync(string role, CancellationToken cancellationToken)
        {
            if (role == "busy")
            {
                throw new ControlRefusedException("A job is waiting for this download, so it cannot be paused.");
            }

            return Record($"stop-download:{role}");
        }

        public Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken) =>
            Task.FromResult(new PairOutcome(true, null, null));

        public async Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken)
        {
            await Record("unpair");
            return new UnpairOutcome(true, "done");
        }

        public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CheckResult>>([]);

        public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken) => Task.FromResult(@"C:\logs");

        public Task ShutdownAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private Task Record(string call)
        {
            Calls.Add(call);
            return Task.CompletedTask;
        }
    }

    private static (ConnectorPipeClient Client, RecordingControl Control) Wire(CallerKind caller = CallerKind.Interactive)
    {
        var control = new RecordingControl();
        var dispatcher = new ControlDispatcher(control);
        return (new ConnectorPipeClient((line, ct) => dispatcher.HandleAsync(line, caller, ct)), control);
    }

    [Fact]
    public async Task Stop_run_sends_the_attempt_id_and_the_force_flag()
    {
        var (client, control) = Wire();

        Assert.True(await client.StopRunAsync(Attempt, false, CancellationToken.None));
        Assert.True(await client.StopRunAsync(Attempt, true, CancellationToken.None));

        Assert.Equal([$"stopRun:{Attempt}:False", $"stopRun:{Attempt}:True"], control.Calls);
    }

    [Fact]
    public async Task A_run_the_service_does_not_hold_is_refused_in_words()
    {
        var (client, control) = Wire();

        var ex = await Assert.ThrowsAsync<PipeCallFailedException>(() => client.StopRunAsync("01JOTHER", false, CancellationToken.None));

        Assert.Equal("That job is no longer running here.", ex.Message);
        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task Turning_a_gpu_on_or_off_sends_its_uuid_and_the_state()
    {
        var (client, control) = Wire();

        await client.SetGpuEnabledAsync(Uuid, false, CancellationToken.None);
        await client.SetGpuEnabledAsync(Uuid, true, CancellationToken.None);

        Assert.Equal([$"gpu:{Uuid}:False", $"gpu:{Uuid}:True"], control.Calls);
    }

    [Fact]
    public async Task A_gpu_uuid_of_the_wrong_shape_never_reaches_the_service()
    {
        var (client, control) = Wire();

        await Assert.ThrowsAsync<PipeCallFailedException>(() => client.SetGpuEnabledAsync("not-a-uuid", false, CancellationToken.None));

        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task The_four_runtime_operations_send_the_role()
    {
        var (client, control) = Wire();

        await client.RuntimeDownloadAsync("tracking", CancellationToken.None);
        await client.RuntimePauseAsync("tracking", CancellationToken.None);
        await client.RuntimeResumeAsync("tracking", CancellationToken.None);
        await client.RuntimeStopAsync("tracking", CancellationToken.None);

        Assert.Equal(["download:tracking", "pause-download:tracking", "resume-download:tracking", "stop-download:tracking"], control.Calls);
    }

    [Fact]
    public async Task A_refusal_of_a_runtime_operation_comes_back_as_its_sentence()
    {
        var (client, _) = Wire();

        var ex = await Assert.ThrowsAsync<PipeCallFailedException>(() => client.RuntimeStopAsync("busy", CancellationToken.None));

        Assert.Equal("A job is waiting for this download, so it cannot be paused.", ex.Message);
    }

    [Fact]
    public async Task A_role_of_the_wrong_shape_is_not_sent_on()
    {
        var (client, control) = Wire();

        await Assert.ThrowsAsync<PipeCallFailedException>(() => client.RuntimeDownloadAsync("Tracking; rm", CancellationToken.None));

        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task A_caller_that_is_not_signed_in_is_refused()
    {
        var (client, control) = Wire(CallerKind.Other);

        await Assert.ThrowsAsync<PipeCallFailedException>(() => client.SetGpuEnabledAsync(Uuid, false, CancellationToken.None));

        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task Pause_until_sends_the_end_time_and_resume_clears_it()
    {
        var (client, control) = Wire();
        var until = new DateTimeOffset(2026, 11, 29, 15, 30, 0, TimeSpan.Zero);

        await client.PauseAsync(until, CancellationToken.None);
        await client.ResumeAsync(CancellationToken.None);

        Assert.Equal([$"pause:{until:O}", "resume"], control.Calls);
    }

    [Fact]
    public async Task The_controller_passes_every_window_operation_to_the_client()
    {
        var client = new FakePipeClient();
        var controller = new TrayController(client);

        await controller.StopRunAsync(Attempt, force: false, CancellationToken.None);
        await controller.StopRunAsync(Attempt, force: true, CancellationToken.None);
        await controller.SetGpuEnabledAsync(Uuid, false, CancellationToken.None);
        await controller.RuntimeDownloadAsync("tracking", CancellationToken.None);
        await controller.RuntimePauseAsync("tracking", CancellationToken.None);
        await controller.RuntimeResumeAsync("tracking", CancellationToken.None);
        await controller.RuntimeStopAsync("tracking", CancellationToken.None);

        Assert.Equal(
            [
                $"stopRun:{Attempt}:stop", $"stopRun:{Attempt}:force", $"gpu:{Uuid}:off",
                "runtimeDownload:tracking", "runtimePause:tracking", "runtimeResume:tracking", "runtimeStop:tracking",
            ],
            client.Calls);
    }

    [Fact]
    public async Task The_controller_pauses_until_a_given_time()
    {
        var client = new FakePipeClient();
        var controller = new TrayController(client);
        var until = new DateTimeOffset(2026, 11, 29, 15, 30, 0, TimeSpan.Zero);

        await controller.PauseUntilAsync(until, CancellationToken.None);

        Assert.Equal([$"pause:{until:O}"], client.Calls);
    }

    [Fact]
    public async Task A_service_that_is_not_there_is_the_not_running_error()
    {
        var client = new FakePipeClient { FailWith = new ServiceNotRunningException() };
        var controller = new TrayController(client);

        await Assert.ThrowsAsync<ServiceNotRunningException>(() => controller.SetGpuEnabledAsync(Uuid, true, CancellationToken.None));
        await Assert.ThrowsAsync<ServiceNotRunningException>(() => controller.StopRunAsync(Attempt, false, CancellationToken.None));
    }

    [Fact]
    public async Task An_empty_answer_is_fine_for_pause_and_not_understood_for_status()
    {
        var client = new ConnectorPipeClient((_, _) => Task.FromResult("{\"ok\":true,\"data\":null}"));

        await client.PauseAsync(null, CancellationToken.None);
        await client.RuntimeStopAsync("tracking", CancellationToken.None);
        var ex = await Assert.ThrowsAsync<PipeCallFailedException>(() => client.GetStatusAsync(CancellationToken.None));

        Assert.Equal("The service's answer is not understood.", ex.Message);
    }
}
