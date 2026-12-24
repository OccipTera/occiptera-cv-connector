using OccipLab.Connector.Cli;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// <c>unpair</c> (Q35, Q33): with the service running it says the machine is unpaired; with no service it says how to start it
/// and exits 3. With <c>--best-effort</c> (the uninstall's path) both of those say so and exit 0, so the uninstall never
/// fails because the unpairing could not reach the service.
/// </summary>
// The tests of one collection never run at the same time: they share the command line's static pipe transport.
[Collection("PipeClient")]
public sealed class UnpairCommandTests : IDisposable
{
    private readonly FakeStreams _streams = new();
    private Func<string, object?, CancellationToken, Task<PipeResult>>? _previousTransport;

    public UnpairCommandTests()
    {
        _previousTransport = PipeClient.Transport;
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

    private static void NoService() =>
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(false, false, PipeClient.NotRunningMessage, null));

    private static void ServiceSays(string error) =>
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(true, false, error, null));

    [Fact]
    public async Task Unpair_with_the_service_running_says_the_machine_is_unpaired()
    {
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(true, true, null, null));

        var code = await Dispatch("unpair");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("unpaired", _streams.OutText);
    }

    [Fact]
    public async Task Unpair_that_could_not_tell_the_server_says_to_remove_the_machine_in_the_web_app()
    {
        var data = System.Text.Json.JsonSerializer.SerializeToElement(
            new OccipLab.Connector.Ipc.UnpairOutcome(false, "Unlinked here, the server was not reached. Remove it in the web app."), OccipLab.Connector.Ipc.PipeJson.Options);
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(true, true, null, data));

        var code = await Dispatch("unpair");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Remove it in the web app", _streams.OutText);
        Assert.DoesNotContain("its credential is gone", _streams.OutText);
    }

    [Fact]
    public async Task Unpair_with_no_service_exits_three_and_says_how_to_start_it()
    {
        NoService();

        var code = await Dispatch("unpair");

        Assert.Equal(ExitCodes.ServiceNotRunning, code);
        Assert.Contains("not running", _streams.ErrText);
    }

    [Fact]
    public async Task Unpair_when_the_service_refuses_exits_one_with_the_reason()
    {
        ServiceSays("The unpairing was refused.");

        var code = await Dispatch("unpair");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("refused", _streams.ErrText);
    }

    [Fact]
    public async Task Best_effort_unpair_with_no_service_exits_zero_with_a_short_note()
    {
        NoService();

        var code = await Dispatch("unpair", "--best-effort");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("not running", _streams.OutText);
        Assert.Equal(string.Empty, _streams.ErrText);
    }

    [Fact]
    public async Task Best_effort_unpair_when_the_call_fails_exits_zero_with_a_short_note()
    {
        ServiceSays("The pipe timed out.");

        var code = await Dispatch("unpair", "--best-effort");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("continues", _streams.OutText);
        Assert.Equal(string.Empty, _streams.ErrText);
    }

    [Fact]
    public async Task Best_effort_unpair_that_reaches_the_service_says_the_machine_is_unpaired()
    {
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(true, true, null, null));

        var code = await Dispatch("unpair", "--best-effort");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("unpaired", _streams.OutText);
    }
}
