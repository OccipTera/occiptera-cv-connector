using System.Text.Json;
using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;

namespace OccipLab.Connector.Core.Tests.Config;

/// <summary>The settings the connector's window adds (design 25 section 4.5): GPUs turned off and a pause with an end.</summary>
public sealed class DisabledGpuConfigTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cfgdisabled").FullName;

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string FilePath => Path.Combine(_root, "config", "config.json");

    [Fact]
    public async Task The_defaults_turn_no_gpu_off_and_end_no_pause()
    {
        Assert.Empty(ConnectorConfig.Default.DisabledGpuUuids);
        Assert.Null(ConnectorConfig.Default.PausedUntil);
        var config = await new JsonConfigStore(new FakePaths(_root)).LoadAsync(CancellationToken.None);
        Assert.Empty(config.DisabledGpuUuids);
        Assert.Null(config.PausedUntil);
    }

    [Fact]
    public async Task Turned_off_gpus_and_the_end_of_a_pause_are_saved_and_read_back()
    {
        var store = new JsonConfigStore(new FakePaths(_root));
        var until = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);
        await store.SaveAsync(ConnectorConfig.Default with { Paused = true, PausedUntil = until, DisabledGpuUuids = ["GPU-AAA", "GPU-BBB"] }, CancellationToken.None);

        var back = await store.LoadAsync(CancellationToken.None);
        Assert.Equal(["GPU-AAA", "GPU-BBB"], back.DisabledGpuUuids);
        Assert.Equal(until, back.PausedUntil);
        Assert.True(back.Paused);
    }

    [Fact]
    public async Task An_older_connector_reading_the_file_finds_every_key_it_knows_and_ignores_the_new_ones()
    {
        var store = new JsonConfigStore(new FakePaths(_root));
        await store.SaveAsync(ConnectorConfig.Default with { MachineName = "Desk PC", DisabledGpuUuids = ["GPU-AAA"] }, CancellationToken.None);

        using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(FilePath)))
        {
            var root = document.RootElement;
            // Every key and type the previous version reads is still there, unchanged.
            foreach (var key in new[] { "apiBaseUrl", "machineName", "scratchDir", "runtime" })
            {
                Assert.Equal(JsonValueKind.String, root.GetProperty(key).ValueKind);
            }

            Assert.Equal(JsonValueKind.False, root.GetProperty("paused").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("allowedGpuUuids").ValueKind);
            Assert.Equal(JsonValueKind.Number, root.GetProperty("concurrency").ValueKind);
        }

        // And a file written by a newer connector (with keys this one has never heard of) still reads here.
        await File.WriteAllTextAsync(FilePath, """{ "machineName": "Desk PC", "someFutureKey": [1, 2], "disabledGpuUuids": ["GPU-AAA"], "pausedUntil": "not a time" }""");
        var read = await store.LoadAsync(CancellationToken.None);
        Assert.Equal("Desk PC", read.MachineName);
        Assert.Equal(["GPU-AAA"], read.DisabledGpuUuids);
        Assert.Null(read.PausedUntil); // a value that is not a time is not a pause end
    }

    [Fact]
    public void A_pause_without_an_end_lasts_until_resumed_and_one_with_an_end_ends_by_itself()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.False(ConnectorConfig.Default.IsPausedAt(now));
        Assert.True((ConnectorConfig.Default with { Paused = true }).IsPausedAt(now.AddYears(1)));
        var timed = ConnectorConfig.Default with { Paused = true, PausedUntil = now.AddMinutes(30) };
        Assert.True(timed.IsPausedAt(now.AddMinutes(29)));
        Assert.False(timed.IsPausedAt(now.AddMinutes(30)));
    }

    [Fact]
    public void A_gpu_is_matched_without_regard_to_case()
    {
        var config = ConnectorConfig.Default with { DisabledGpuUuids = ["GPU-abc"] };
        Assert.True(config.IsGpuDisabled("GPU-ABC"));
        Assert.False(config.IsGpuDisabled("GPU-DEF"));
    }
}

public sealed class DisabledGpuSetterTests
{
    private readonly FakeConfigStore _store = new();
    private readonly FakeGpuProbe _probe = new();
    private readonly ConfigSetter _setter;

    public DisabledGpuSetterTests()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-AAA", 24576, 20000));
        _probe.Gpus.Add(FakeGpuProbe.Gpu(1, "GPU-BBB", 24576, 20000));
        _setter = new ConfigSetter(_store, _probe);
    }

    [Fact]
    public async Task Gpu_disabled_accepts_uuids_and_indexes_and_stores_uuids()
    {
        await _setter.SetAsync("gpu.disabled", "1, GPU-AAA", CancellationToken.None);
        Assert.Equal(["GPU-BBB", "GPU-AAA"], _store.Config.DisabledGpuUuids);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("None")]
    [InlineData("")]
    public async Task Gpu_disabled_none_turns_every_gpu_back_on(string value)
    {
        _store.Config = ConnectorConfig.Default with { DisabledGpuUuids = ["GPU-AAA"] };
        await _setter.SetAsync("gpu.disabled", value, CancellationToken.None);
        Assert.Empty(_store.Config.DisabledGpuUuids);
    }

    [Fact]
    public async Task Gpu_disabled_rejects_a_gpu_that_is_not_on_the_machine_and_names_the_setting()
    {
        var error = await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("gpu.disabled", "GPU-ZZZ", CancellationToken.None));
        Assert.Contains("gpu.disabled", error.Message, StringComparison.Ordinal);
        Assert.Contains("GPU-ZZZ", error.Message, StringComparison.Ordinal);
        Assert.Empty(_store.Config.DisabledGpuUuids);
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("gpu.disabled", "7", CancellationToken.None));
    }
}
