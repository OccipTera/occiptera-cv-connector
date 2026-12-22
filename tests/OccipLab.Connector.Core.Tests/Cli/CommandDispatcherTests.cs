using OccipLab.Connector.Cli;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The command table and the exit codes (Q35): a wrong argument prints the usage line of that command and exits 2, an
/// unknown command exits 2, and every command answers --help with its usage line and exit 0.
/// </summary>
public sealed class CommandDispatcherTests : IDisposable
{
    private readonly FakeStreams _streams = new();

    public void Dispose()
    {
        _streams.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task<int> Dispatch(params string[] args) =>
        Program.DispatchAsync(args, CancellationToken.None, _streams.Out, _streams.Err);

    [Fact]
    public async Task No_command_prints_the_usage_and_exits_two()
    {
        var code = await Dispatch();
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("occiplab-connector pair", _streams.OutText);
        Assert.Contains("occiplab-connector doctor", _streams.OutText);
    }

    [Fact]
    public async Task An_unknown_command_exits_two_and_names_it()
    {
        var code = await Dispatch("teleport");
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("teleport", _streams.ErrText);
    }

    [Fact]
    public async Task Help_exits_zero_and_prints_the_commands()
    {
        var code = await Dispatch("--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("occiplab-connector run", _streams.OutText);
    }

    [Theory]
    [InlineData("pair")]
    [InlineData("doctor")]
    [InlineData("install")]
    [InlineData("uninstall")]
    [InlineData("run")]
    [InlineData("status")]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("stop")]
    [InlineData("logs")]
    [InlineData("config")]
    [InlineData("unpair")]
    public async Task Every_command_answers_help_with_its_usage_line(string command)
    {
        var code = await Dispatch(command, "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains($"occiplab-connector {command}", _streams.OutText);
    }

    [Fact]
    public async Task Pair_without_a_code_exits_two_with_the_usage_line()
    {
        var code = await Dispatch("pair");
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("the pairing code is missing", _streams.ErrText);
        Assert.Contains("occiplab-connector pair", _streams.ErrText);
    }

    [Theory]
    [InlineData("pair", "ABC")]
    [InlineData("pair", "ABCDEFGHI")]
    [InlineData("pair", "AB$DEF12")]
    public async Task A_pair_code_that_is_not_eight_letters_or_numbers_exits_two(params string[] args)
    {
        var code = await Dispatch(args);
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("pairing code", _streams.ErrText);
    }

    [Fact]
    public async Task Config_without_a_sub_command_exits_two()
    {
        var code = await Dispatch("config");
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("set or get", _streams.ErrText);
    }

    [Fact]
    public async Task Config_set_without_a_value_exits_two()
    {
        var code = await Dispatch("config", "set", "concurrency");
        Assert.Equal(ExitCodes.BadUsage, code);
    }

    [Fact]
    public async Task Run_with_a_positional_argument_exits_two()
    {
        var code = await Dispatch("run", "something");
        Assert.Equal(ExitCodes.BadUsage, code);
    }

    [Fact]
    public async Task Logs_with_an_argument_exits_two()
    {
        var code = await Dispatch("logs", "verbose");
        Assert.Equal(ExitCodes.BadUsage, code);
    }
}
