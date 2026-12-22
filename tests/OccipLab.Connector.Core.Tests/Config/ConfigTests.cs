using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;

namespace OccipLab.Connector.Core.Tests.Config;

public class JsonConfigStoreTests : IDisposable
{
    private readonly string _root;
    private readonly JsonConfigStore _store;

    public JsonConfigStoreTests()
    {
        _root = Directory.CreateTempSubdirectory("cfgstore").FullName;
        _store = new JsonConfigStore(new FakePaths(_root));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string FilePath => Path.Combine(_root, "config", "config.json");

    [Fact]
    public async Task A_missing_file_gives_the_defaults()
    {
        var config = await _store.LoadAsync(CancellationToken.None);
        Assert.Equal(ConnectorConfig.Default, config);
        Assert.Equal(1, config.Concurrency);
        Assert.Equal(50, config.CacheMaxGb);
        Assert.Equal("native", config.Runtime);
        Assert.False(config.PowerAllowOnBattery);
        Assert.Equal(0, config.MinFreeVramMb);
    }

    [Fact]
    public async Task A_saved_config_reads_back_the_same()
    {
        var config = ConnectorConfig.Default with
        {
            ApiBaseUrl = "https://api.example.com",
            MachineName = "Desk PC",
            Paused = true,
            AllowedGpuUuids = new List<string> { "GPU-1", "GPU-2" },
            MinFreeVramMb = 4096,
            Workloads = new List<string> { "tracking.run" },
            Concurrency = 3,
            ScratchDir = "/scratch",
            CacheMaxGb = 12,
            PowerAllowOnBattery = true,
            Proxy = "http://proxy:8080",
            Runtime = "docker",
        };
        await _store.SaveAsync(config, CancellationToken.None);
        var back = await _store.LoadAsync(CancellationToken.None);
        // The lists are compared by content (a record compares its lists by reference).
        Assert.Equal(
            config with { AllowedGpuUuids = [], Workloads = [], DisabledGpuUuids = [] },
            back with { AllowedGpuUuids = [], Workloads = [], DisabledGpuUuids = [] });
        Assert.Equal(["GPU-1", "GPU-2"], back.AllowedGpuUuids.ToArray());
        Assert.Equal(["tracking.run"], back.Workloads.ToArray());
    }

    [Fact]
    public async Task A_key_the_connector_does_not_know_survives_a_save()
    {
        await _store.SaveAsync(ConnectorConfig.Default with { MachineName = "Desk PC" }, CancellationToken.None);
        var text = await File.ReadAllTextAsync(FilePath);
        // Insert a key the connector does not know, beside one it does not overwrite on this save.
        await File.WriteAllTextAsync(FilePath, text.Replace("\"apiBaseUrl\":", "\"futureKey\": 42, \"apiBaseUrl\":"));
        await _store.SaveAsync(ConnectorConfig.Default with { MachineName = "Desk PC", Concurrency = 2 }, CancellationToken.None);

        var saved = await File.ReadAllTextAsync(FilePath);
        Assert.Equal(42, System.Text.Json.JsonDocument.Parse(saved).RootElement.GetProperty("futureKey").GetInt32());
        Assert.Equal(2, (await _store.LoadAsync(CancellationToken.None)).Concurrency);
    }

    [Fact]
    public async Task A_save_leaves_no_temp_file_behind()
    {
        await _store.SaveAsync(ConnectorConfig.Default, CancellationToken.None);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "*.tmp"));
    }

    [Fact]
    public async Task A_broken_file_is_reported_not_guessed_at()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        await File.WriteAllTextAsync(FilePath, "{ not json");
        await Assert.ThrowsAsync<ConfigStoreException>(() => _store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_file_with_a_wrong_type_for_a_key_falls_back_to_the_default()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        await File.WriteAllTextAsync(FilePath, """{ "concurrency": "three", "cacheMaxGb": 25 }""");
        var config = await _store.LoadAsync(CancellationToken.None);
        Assert.Equal(1, config.Concurrency);
        Assert.Equal(25, config.CacheMaxGb);
    }

    [Fact]
    public async Task The_serialized_config_never_holds_a_credential_or_a_token()
    {
        // The config has no field that could hold a credential or a token: the file never names one. (A machine name is the user's own text.)
        await _store.SaveAsync(ConnectorConfig.Default with { ApiBaseUrl = "https://api.example.com", MachineName = "Desk PC" }, CancellationToken.None);
        var saved = await File.ReadAllTextAsync(FilePath);
        Assert.DoesNotContain("cvfc_", saved, StringComparison.Ordinal);
        foreach (var word in new[] { "credential", "token", "secret", "password", "bundleKey" })
        {
            Assert.DoesNotContain(word, saved, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public class ConfigSetterTests : IDisposable
{
    private readonly FakeConfigStore _store = new();
    private readonly FakeGpuProbe _probe = new();
    private readonly ConfigSetter _setter;

    public ConfigSetterTests()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-AAA", 24576, 20000));
        _probe.Gpus.Add(FakeGpuProbe.Gpu(1, "GPU-BBB", 24576, 20000));
        _setter = new ConfigSetter(_store, _probe);
    }

    public void Dispose() => GC.SuppressFinalize(this);

    [Fact]
    public async Task The_web_address_must_be_https_and_an_empty_value_clears_it()
    {
        await _setter.SetAsync("webUrl", "https://app.example.com", CancellationToken.None);
        Assert.Equal("https://app.example.com/", _store.Config.WebUrl);

        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("webUrl", "http://app.example.com", CancellationToken.None));
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("webUrl", "calc.exe", CancellationToken.None));

        await _setter.SetAsync("webUrl", "", CancellationToken.None);
        Assert.Null(_store.Config.WebUrl);
    }

    [Fact]
    public async Task Gpu_allow_accepts_uuids_and_indexes_and_stores_uuids()
    {
        await _setter.SetAsync("gpu.allow", "0, GPU-BBB", CancellationToken.None);
        Assert.Equal(["GPU-AAA", "GPU-BBB"], _store.Config.AllowedGpuUuids);
    }

    [Fact]
    public async Task Gpu_allow_with_an_empty_value_clears_the_allowed_gpus()
    {
        _store.Config = ConnectorConfig.Default with { AllowedGpuUuids = ["GPU-AAA"] };
        await _setter.SetAsync("gpu.allow", "", CancellationToken.None);
        Assert.Empty(_store.Config.AllowedGpuUuids);
    }

    [Fact]
    public async Task Gpu_allow_rejects_a_gpu_that_is_not_on_the_machine()
    {
        var error = await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("gpu.allow", "GPU-ZZZ", CancellationToken.None));
        Assert.Contains("GPU-ZZZ", error.Message);
    }

    [Fact]
    public async Task Gpu_allow_rejects_an_index_out_of_range()
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("gpu.allow", "5", CancellationToken.None));
    }

    [Theory]
    [InlineData("gpu.minFreeVramMb", "4096", 4096)]
    [InlineData("gpu.minFreeVramMb", "0", 0)]
    public async Task Gpu_min_free_vram_accepts_a_whole_number_of_megabytes(string key, string value, int expected)
    {
        await _setter.SetAsync(key, value, CancellationToken.None);
        Assert.Equal(expected, _store.Config.MinFreeVramMb);
    }

    [Theory]
    [InlineData("gpu.minFreeVramMb", "-1")]
    [InlineData("gpu.minFreeVramMb", "a lot")]
    public async Task Gpu_min_free_vram_rejects_values_that_are_not_a_whole_number(string key, string value)
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync(key, value, CancellationToken.None));
    }

    [Fact]
    public async Task Workloads_accepts_a_comma_separated_list_of_kinds()
    {
        await _setter.SetAsync("workloads", "tracking.run, training.run", CancellationToken.None);
        Assert.Equal(["tracking.run", "training.run"], _store.Config.Workloads);
    }

    [Fact]
    public async Task Workloads_accepts_an_empty_value_to_allow_everything()
    {
        _store.Config = ConnectorConfig.Default with { Workloads = ["tracking.run"] };
        await _setter.SetAsync("workloads", "", CancellationToken.None);
        Assert.Empty(_store.Config.Workloads);
    }

    [Fact]
    public async Task Workloads_rejects_a_kind_with_unsafe_characters()
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("workloads", "tracking.run; rm", CancellationToken.None));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("8", 8)]
    public async Task Concurrency_accepts_a_number_between_one_and_eight(string value, int expected)
    {
        await _setter.SetAsync("concurrency", value, CancellationToken.None);
        Assert.Equal(expected, _store.Config.Concurrency);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("9")]
    [InlineData("two")]
    public async Task Concurrency_rejects_a_number_outside_one_to_eight(string value)
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("concurrency", value, CancellationToken.None));
    }

    [Fact]
    public async Task Scratch_dir_accepts_a_folder_path()
    {
        await _setter.SetAsync("scratchDir", "D:\\scratch", CancellationToken.None);
        Assert.Equal("D:\\scratch", _store.Config.ScratchDir);
    }

    [Fact]
    public async Task Scratch_dir_rejects_an_empty_value()
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("scratchDir", "  ", CancellationToken.None));
    }

    [Theory]
    [InlineData("100", 100)]
    [InlineData("1", 1)]
    public async Task Cache_max_gb_accepts_a_whole_number_of_gigabytes(string value, int expected)
    {
        await _setter.SetAsync("cache.maxGb", value, CancellationToken.None);
        Assert.Equal(expected, _store.Config.CacheMaxGb);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("half")]
    public async Task Cache_max_gb_rejects_values_below_one(string value)
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("cache.maxGb", value, CancellationToken.None));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("no", false)]
    public async Task Power_allow_on_battery_accepts_true_and_false(string value, bool expected)
    {
        await _setter.SetAsync("power.allowOnBattery", value, CancellationToken.None);
        Assert.Equal(expected, _store.Config.PowerAllowOnBattery);
    }

    [Fact]
    public async Task Power_allow_on_battery_rejects_anything_else()
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("power.allowOnBattery", "sometimes", CancellationToken.None));
    }

    [Fact]
    public async Task Proxy_accepts_an_address_and_an_empty_value_clears_it()
    {
        await _setter.SetAsync("proxy", "http://proxy:8080", CancellationToken.None);
        Assert.Equal("http://proxy:8080", _store.Config.Proxy);
        await _setter.SetAsync("proxy", "", CancellationToken.None);
        Assert.Null(_store.Config.Proxy);
    }

    [Theory]
    [InlineData("native", "native")]
    [InlineData("docker", "docker")]
    public async Task Runtime_accepts_native_and_docker(string value, string expected)
    {
        await _setter.SetAsync("runtime", value, CancellationToken.None);
        Assert.Equal(expected, _store.Config.Runtime);
    }

    [Fact]
    public async Task Runtime_rejects_anything_else()
    {
        await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("runtime", "podman", CancellationToken.None));
    }

    [Fact]
    public async Task An_unknown_key_is_rejected_with_the_list_of_the_keys()
    {
        var error = await Assert.ThrowsAsync<ConfigSettingException>(() => _setter.SetAsync("gpu.allowAll", "1", CancellationToken.None));
        Assert.Contains("gpu.allow", error.Message);
    }
}
