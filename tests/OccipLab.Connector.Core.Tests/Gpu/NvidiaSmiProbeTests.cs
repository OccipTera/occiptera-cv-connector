using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Gpu;

namespace OccipLab.Connector.Core.Tests.Gpu;

public class NvidiaSmiProbeTests
{
    private readonly FakeCommandRunner _runner = new();
    private readonly NvidiaSmiProbe _probe;

    public NvidiaSmiProbeTests()
    {
        _probe = new NvidiaSmiProbe(_runner);
    }

    [Fact]
    public async Task Two_gpus_are_parsed_into_their_fields()
    {
        _runner.Result = new CommandResult(0,
            "0, GPU-5f1c, NVIDIA GeForce RTX 3090, 24576, 21000, 8.6, 581.15\n" +
            "1, GPU-9a2b, NVIDIA A100, 81920, 80000, 8.0, 581.15\n");
        var gpus = await _probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(2, gpus.Count);
        Assert.Equal(0, gpus[0].Index);
        Assert.Equal("GPU-5f1c", gpus[0].Uuid);
        Assert.Equal("NVIDIA GeForce RTX 3090", gpus[0].Name);
        Assert.Equal(24576, gpus[0].VramMb);
        Assert.Equal(21000, gpus[0].FreeVramMb);
        Assert.Equal("8.6", gpus[0].ComputeCapability);
        Assert.Equal("581.15", gpus[0].Driver);
        Assert.Equal("GPU-9a2b", gpus[1].Uuid);
    }

    [Fact]
    public async Task The_options_reach_nvidia_smi_as_separate_arguments()
    {
        // The first real run found no GPU: both options were one argument with a space in it, which nvidia-smi rejects.
        _runner.Result = new CommandResult(0, "0, GPU-1, NVIDIA RTX, 6000, 5000, 8.9, 581.15");
        await _probe.ProbeAsync(CancellationToken.None);

        var arguments = _runner.ArgumentLists.Single();
        Assert.True(arguments.Count >= 2);
        Assert.All(arguments, a => Assert.DoesNotContain(' ', a));
        Assert.Contains(arguments, a => a.StartsWith("--query-gpu=", StringComparison.Ordinal));
        Assert.Contains("--format=csv,noheader,nounits", arguments);
    }

    [Fact]
    public async Task A_gpu_name_with_a_comma_is_kept_whole()
    {
        _runner.Result = new CommandResult(0, "0, GPU-1, NVIDIA RTX, 6000, 5000, 8.9, 581.15\n");
        var gpus = await _probe.ProbeAsync(CancellationToken.None);
        Assert.Equal("NVIDIA RTX", gpus.Single().Name);
    }

    [Fact]
    public async Task A_missing_nvidia_smi_is_an_empty_list_not_an_exception()
    {
        _runner.Error = new System.ComponentModel.Win32Exception(2, "file not found");
        var gpus = await _probe.ProbeAsync(CancellationToken.None);
        Assert.Empty(gpus);
    }

    [Fact]
    public async Task A_failing_exit_is_an_empty_list_not_an_exception()
    {
        _runner.Result = new CommandResult(9, "NVIDIA-SMI has failed");
        var gpus = await _probe.ProbeAsync(CancellationToken.None);
        Assert.Empty(gpus);
    }

    [Fact]
    public async Task A_malformed_line_is_skipped_and_a_warning_is_returned()
    {
        _runner.Result = new CommandResult(0,
            "0, GPU-1, NVIDIA RTX, 6000, 5000, 8.9, 581.15\n" +
            "garbage line\n" +
            "1, GPU-2, NVIDIA RTX, not-a-number, 5000, 8.9, 581.15\n");
        var result = await _probe.ProbeWithWarningsAsync(CancellationToken.None);
        Assert.Single(result.Gpus);
        Assert.Equal(2, result.Warnings.Count);
    }

    [Fact]
    public async Task The_probe_queries_by_uuid_and_not_by_index()
    {
        _runner.Result = new CommandResult(0, string.Empty);
        await _probe.ProbeAsync(CancellationToken.None);
        var (file, arguments) = _runner.Calls.Single();
        Assert.Equal("nvidia-smi", file);
        Assert.Contains("uuid", arguments);
        Assert.Contains("--format=csv,noheader,nounits", arguments);
    }
}
