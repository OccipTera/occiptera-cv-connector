using System.Globalization;
using System.Text.Json;
using OccipLab.Connector.Cli;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// <c>status</c> from the service (Q35): the plain form is sentences with the machine, the state, the GPUs, the current run
/// and the last error; nothing of the credential can appear, because the pipe's types have no field for it. With no service
/// the command says so and exits 3.
/// </summary>
// The tests of one collection never run at the same time: they share the command line's static pipe transport.
[Collection("PipeClient")]
public sealed class StatusCommandTests : IDisposable
{
    private readonly FakeStreams _streams = new();
    private readonly FakeControl _control = new();
    private Func<string, object?, CancellationToken, Task<PipeResult>>? _previousTransport;

    public StatusCommandTests()
    {
        _previousTransport = PipeClient.Transport;
        var dispatcher = new ControlDispatcher(_control);
        PipeClient.Transport = async (op, args, ct) =>
        {
            var line = JsonSerializer.Serialize(new { op, args }, PipeJson.Options);
            var answer = await dispatcher.HandleAsync(line, CallerKind.Interactive, ct);
            var response = JsonSerializer.Deserialize<PipeResponse>(answer, PipeJson.Options);
            return response is null
                ? new PipeResult(true, false, "The service's answer is not understood.", null)
                : new PipeResult(true, response.Ok, response.Error, response.Data);
        };
    }

    public void Dispose()
    {
        if (_previousTransport is not null)
        {
            PipeClient.Transport = _previousTransport;
        }

        _streams.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task<int> Dispatch(params string[] args) =>
        Program.DispatchAsync(args, CancellationToken.None, _streams.Out, _streams.Err);

    [Fact]
    public async Task Status_prints_the_machine_the_state_the_gpus_and_the_run()
    {
        _control.Status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null,
            [new GpuStatus("GeForce RTX 3090", 24576, 21000)],
            new CurrentRunStatus("1001", "tracking.run", 41), null, null, "0.1.0");

        var code = await Dispatch("status");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Machine: Desk PC", _streams.OutText);
        Assert.Contains("State: working", _streams.OutText);
        Assert.Contains("GeForce RTX 3090", _streams.OutText);
        Assert.Contains("Running: 1001 (tracking.run)", _streams.OutText);
    }

    [Fact]
    public async Task Status_says_when_the_machine_is_not_paired_or_paused()
    {
        _control.Status = new StatusDto(
            ConnectorState.NotPaired, "Desk PC", null, false, false, null, [], null, null, null, "0.1.0");
        var code = await Dispatch("status");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("State: not paired", _streams.OutText);

        _control.Status = new StatusDto(
            ConnectorState.Paused, "Desk PC", "Desk PC", true, true, null, [], null, null, null, "0.1.0");
        _streams.Out.GetStringBuilder().Clear();
        await Dispatch("status");
        Assert.Contains("State: paused", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_the_last_error_when_there_is_one()
    {
        _control.Status = new StatusDto(
            ConnectorState.NeedsAttention, "Desk PC", "Desk PC", true, false, null, [], null, null,
            "the credential was revoked by the server; pair the machine again", "0.1.0");

        await Dispatch("status");

        Assert.Contains("Last error: the credential was revoked", _streams.OutText);
    }

    [Fact]
    public async Task Status_json_prints_the_dto_as_json()
    {
        _control.Status = new StatusDto(
            ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0");

        var code = await Dispatch("status", "--json");

        Assert.Equal(ExitCodes.Ok, code);
        using var doc = JsonDocument.Parse(_streams.OutText);
        Assert.Equal("Desk PC", doc.RootElement.GetProperty("machineName").GetString());
        Assert.Equal("idle", doc.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Status_with_no_service_says_so_and_exits_three()
    {
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(false, false, PipeClient.NotRunningMessage, null));

        var code = await Dispatch("status");

        Assert.Equal(ExitCodes.ServiceNotRunning, code);
        Assert.Contains(PipeClient.NotRunningMessage, _streams.ErrText);
    }

    [Fact]
    public async Task Status_says_when_a_gpu_is_turned_off()
    {
        _control.Status = new StatusDto(
            ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null,
            [new GpuStatus("GeForce RTX 3090", 24576, 24576, Enabled: false)],
            null, null, null, "0.1.0");

        await Dispatch("status");

        Assert.Contains("GPU: GeForce RTX 3090, 24576 of 24576 MB free - turned off", _streams.OutText);
    }

    [Fact]
    public async Task Status_says_who_is_using_a_gpu()
    {
        _control.Status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null,
            [new GpuStatus("GeForce RTX 3090", 24576, 21000, InUseBy: "tracking")],
            null, null, null, "0.1.0");

        await Dispatch("status");

        Assert.Contains("GPU: GeForce RTX 3090, 21000 of 24576 MB free - in use by tracking", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_the_pause_end_in_local_time()
    {
        var until = DateTimeOffset.Now.AddHours(2);
        var expected = TimeZoneInfo.ConvertTime(until, TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture);
        _control.Status = new StatusDto(
            ConnectorState.Paused, "Desk PC", "Desk PC", true, true, until, [], null, null, null, "0.1.0");

        await Dispatch("status");

        Assert.Contains($"Paused until {expected}", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_a_run_with_percent_and_frames()
    {
        _control.Status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runs: [new RunStatus("a1", "tracking", "Hive entrance, morning", 41.4, "tracking frames", 412, 1000, RunPhase.Running, DateTimeOffset.Now)]);

        await Dispatch("status");

        Assert.Contains("Run  tracking \"Hive entrance, morning\" - 41% (tracking frames 412 of 1000)", _streams.OutText);
    }

    [Fact]
    public async Task Status_falls_back_to_the_attempt_id_when_the_job_has_no_name()
    {
        _control.Status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runs: [new RunStatus("a1", "tracking", null, null, null, null, null, RunPhase.Running, DateTimeOffset.Now)]);

        await Dispatch("status");

        Assert.Contains("Run  tracking \"a1\"", _streams.OutText);
    }

    [Fact]
    public async Task Status_says_when_a_run_is_stopping()
    {
        _control.Status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runs: [new RunStatus("a1", "tracking", "Job", 10.0, null, null, null, RunPhase.Stopping, DateTimeOffset.Now)]);

        await Dispatch("status");

        Assert.Contains("Run  tracking \"Job\" - 10% - stopping", _streams.OutText);
    }

    [Fact]
    public async Task Status_says_when_a_run_is_preparing()
    {
        _control.Status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runs: [new RunStatus("a1", "training", "Job", null, null, null, null, RunPhase.Preparing, DateTimeOffset.Now)]);

        await Dispatch("status");

        Assert.Contains("Run  training \"Job\" - preparing", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_a_downloading_runtime_with_gb_progress()
    {
        _control.Status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runtimes: [new RuntimeStatus("training", "1.2.0", RuntimePhase.Downloading, 214748365, 536870912, 322122547, 10485760, "training", null)]);

        await Dispatch("status");

        Assert.Contains("Runtime  training 1.2.0 - downloading 0.2 of 0.5 GB", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_a_ready_runtime()
    {
        _control.Status = new StatusDto(
            ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runtimes: [new RuntimeStatus("tracking", "1.0.0", RuntimePhase.Ready, 1073741824, 1073741824, 0, 0, null, null)]);

        await Dispatch("status");

        Assert.Contains("Runtime  tracking 1.0.0 - ready", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_a_missing_runtime_with_its_size()
    {
        _control.Status = new StatusDto(
            ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runtimes: [new RuntimeStatus("training", "1.2.0", RuntimePhase.Missing, 0, 5368709120, 5368709120, 0, "training", null)]);

        await Dispatch("status");

        Assert.Contains("Runtime  training 1.2.0 - not downloaded (5.0 GB)", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_a_paused_runtime_with_its_progress()
    {
        _control.Status = new StatusDto(
            ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runtimes: [new RuntimeStatus("training", "1.2.0", RuntimePhase.Paused, 214748365, 536870912, 322122547, 0, "training", null)]);

        await Dispatch("status");

        Assert.Contains("Runtime  training 1.2.0 - paused at 0.2 of 0.5 GB", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_a_failed_runtime_with_its_problem()
    {
        _control.Status = new StatusDto(
            ConnectorState.NeedsAttention, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0",
            Runtimes: [new RuntimeStatus("training", "1.2.0", RuntimePhase.Failed, 0, 536870912, 536870912, 0, "training", "the download was refused")]);

        await Dispatch("status");

        Assert.Contains("Runtime  training 1.2.0 - failed: the download was refused", _streams.OutText);
    }

    [Fact]
    public async Task Status_prints_no_run_or_runtime_lines_when_the_lists_are_null()
    {
        _control.Status = new StatusDto(
            ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null, [], null, null, null, "0.1.0");

        await Dispatch("status");

        Assert.DoesNotContain("Run ", _streams.OutText);
        Assert.DoesNotContain("Runtime ", _streams.OutText);
    }

    [Fact]
    public async Task Pause_resume_and_stop_go_to_the_service()
    {
        Assert.Equal(ExitCodes.Ok, await Dispatch("pause"));
        Assert.Equal(ExitCodes.Ok, await Dispatch("resume"));
        Assert.Equal(ExitCodes.Ok, await Dispatch("stop"));
        Assert.Contains("pause", _control.Calls);
        Assert.Contains("resume", _control.Calls);
        Assert.Contains("stop", _control.Calls);
    }

    [Fact]
    public async Task Unpair_by_a_plain_user_is_refused_by_the_policy_and_says_why()
    {
        // 04 section 2a: unpairing needs an elevated administrator, so a second person signed in cannot take the machine.
        var code = await Dispatch("unpair");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("administrator", _streams.ErrText);
        Assert.DoesNotContain("unpair", _control.Calls);
    }

    [Fact]
    public async Task Pause_with_no_service_exits_three()
    {
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(false, false, PipeClient.NotRunningMessage, null));

        var code = await Dispatch("pause");

        Assert.Equal(ExitCodes.ServiceNotRunning, code);
    }

    [Fact]
    public async Task A_refused_pair_answer_is_printed_and_exits_one()
    {
        _control.Status = _control.Status with { Paired = true };
        _control.PairMessage = "That needs an administrator on this computer.";

        var code = await Dispatch("pair", "ABCDEF12", "--dev", "--api", "https://api.example.com");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("administrator", _streams.ErrText);
    }
}
