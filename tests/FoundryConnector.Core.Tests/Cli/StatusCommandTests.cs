using System.Text.Json;
using FoundryConnector.Cli;
using FoundryConnector.Ipc;

namespace FoundryConnector.Core.Tests.Cli;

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

        var code = await Dispatch("pair", "ABCDEF12", "--api", "https://api.example.com");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("administrator", _streams.ErrText);
    }
}
