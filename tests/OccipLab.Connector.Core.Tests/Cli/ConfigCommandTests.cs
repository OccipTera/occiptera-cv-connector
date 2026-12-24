using OccipLab.Connector.Cli;
using OccipLab.Connector.Config;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// <c>config set</c> and <c>config get</c> against a temp config store (Q35): a set is validated and saved, a get prints the
/// value, and a setting the connector does not know is refused with the list of the ones it does.
/// </summary>
public sealed class ConfigCommandTests : IDisposable
{
    private readonly FakeStreams _streams = new();

    public void Dispose()
    {
        _streams.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task<int> Dispatch(params string[] args) =>
        Program.DispatchAsync(args, CancellationToken.None, _streams.Out, _streams.Err, _streams.Paths);

    private static async Task<ConnectorConfig> LoadAsync(IPaths paths) =>
        await new JsonConfigStore(paths).LoadAsync(CancellationToken.None);

    [Fact]
    public async Task Config_set_saves_the_value_and_get_prints_it()
    {
        Assert.Equal(ExitCodes.Ok, await Dispatch("config", "set", "concurrency", "4"));

        var config = await LoadAsync(_streams.Paths);
        Assert.Equal(4, config.Concurrency);

        _streams.Out.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Ok, await Dispatch("config", "get", "concurrency"));
        Assert.Contains("4", _streams.OutText);
    }

    [Fact]
    public async Task Config_set_says_a_running_service_sees_it_on_its_next_start()
    {
        await Dispatch("config", "set", "cache.maxGb", "80");
        Assert.Contains("takes effect on its next start", _streams.OutText);
    }

    [Fact]
    public async Task Config_set_refuses_a_value_the_setting_does_not_accept()
    {
        var code = await Dispatch("config", "set", "concurrency", "99");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("between 1 and 8", _streams.ErrText);

        var config = await LoadAsync(_streams.Paths);
        Assert.Equal(ConnectorConfig.Default.Concurrency, config.Concurrency);
    }

    [Fact]
    public async Task Config_set_refuses_an_unknown_setting_and_names_the_known_ones()
    {
        var code = await Dispatch("config", "set", "gpu.color", "red");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("not known", _streams.ErrText);
        Assert.Contains("gpu.allow", _streams.ErrText);
    }

    [Fact]
    public async Task Config_get_refuses_an_unknown_setting()
    {
        var code = await Dispatch("config", "get", "gpu.color");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("not known", _streams.ErrText);
    }

    [Fact]
    public async Task Config_get_prints_the_default_when_nothing_is_set()
    {
        var code = await Dispatch("config", "get", "runtime");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("native", _streams.OutText);
    }
}
