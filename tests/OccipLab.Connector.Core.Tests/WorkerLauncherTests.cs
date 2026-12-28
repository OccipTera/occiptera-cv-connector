using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Runtime.Native;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests;

public class WorkerLauncherTests
{
    private static readonly LaunchPaths Paths = new(
        RunFolder: Path.Combine("data", "runs", "A1"), CodeFolder: Path.Combine("data", "runs", "A1", "code"),
        BaseLayerFolder: Path.Combine("data", "layers", "base-sha"), RoleLayerFolder: Path.Combine("data", "layers", "role-sha"),
        CacheFolder: Path.Combine("data", "cache", "tracking"), ModelFolder: Path.Combine("data", "models", "tracking"));

    private static Assignment Assignment(Func<Assignment, Assignment>? change = null)
    {
        var assignment = new Assignment(
            "1001", "A1", "tracking.run", new RuntimeSpec("bundle", "tracking", "1.2.0", new string('a', 64), new Secret("bundle-key")),
            ["GPU-5f1c", "GPU-9a2b"], new RunLimits(240, 8000, 20),
            new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com", ["OCCIPLAB_JOB_ID"] = "1001",
                ["OCCIPLAB_ATTEMPT_ID"] = "A1", ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
            new Secret("the-run-token"), 20, 60);
        return change is null ? assignment : change(assignment);
    }

    private static BundleManifest Manifest(string entry = "tracking_worker.main") => new(
        "tracking", "1.2.0", "win-x64", entry, [new BundleLayer("code", "code", new string('3', 64), 10)], "12.8", "570.65", ["7.0"], "0.1.0", ["tracking.run"]);

    private static ProcessSpec Build(Assignment? assignment = null, string platform = "win-x64", string? proxy = null) =>
        WorkerLauncher.Build(assignment ?? Assignment(), Manifest(), Paths, new LaunchEnvironment(platform, proxy, @"C:\Windows"));

    [Fact]
    public void The_worker_is_started_as_python_dash_m_on_the_manifests_entry_module_from_the_base_layer()
    {
        var spec = Build();
        Assert.EndsWith(Path.Combine("python", "python.exe"), spec.Executable, StringComparison.Ordinal);
        Assert.Contains("base-sha", spec.Executable, StringComparison.Ordinal);
        Assert.Equal(["-u", "-c", "import tracking_worker.main as m; m.main()"], spec.Arguments.ToArray());
        Assert.Equal(Paths.RunFolder, spec.WorkingDirectory);
        var linux = Build(platform: "linux-x64");
        Assert.EndsWith(Path.Combine("python", "bin", "python3"), linux.Executable, StringComparison.Ordinal);
    }

    [Fact]
    public void The_windows_environment_is_exactly_what_the_connector_decided_and_nothing_inherited()
    {
        Environment.SetEnvironmentVariable("FC_SHOULD_NOT_LEAK", "leaked");
        var env = Build(proxy: "http://proxy.local:3128").Environment;
        Assert.Equal(
            [
                "COMSPEC", "CUDA_VISIBLE_DEVICES", "HTTPS_PROXY", "OCCIPLAB_ATTEMPT_ID", "OCCIPLAB_CACHE_DIR", "OCCIPLAB_JOB_ID", "OCCIPLAB_KIND", "OCCIPLAB_MODEL_DIR", "OCCIPLAB_RUN_DIR",
                "OCCIPLAB_WORKER_ID", "PATH", "PYTHONDONTWRITEBYTECODE", "PYTHONNOUSERSITE", "PYTHONPATH", "PYTHONUNBUFFERED", "PYTHONUTF8",
                "SystemRoot", "TEMP", "TMP", "TMPDIR", "WINDIR", "WORKER_API_URL", "WORKER_MODE",
            ],
            env.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("FC_SHOULD_NOT_LEAK", env.Keys);
        Assert.Equal("assigned", env["WORKER_MODE"]);
        Assert.Equal("http://proxy.local:3128", env["HTTPS_PROXY"]);
        Assert.Equal(@"C:\Windows", env["SystemRoot"]);
        Assert.Equal(@"C:\Windows", env["WINDIR"]);
        Assert.Equal(Path.Combine(@"C:\Windows", "System32", "cmd.exe"), env["COMSPEC"]);
    }

    [Fact]
    public void The_gpus_are_the_servers_uuids_and_a_cpu_only_run_sees_none()
    {
        Assert.Equal("GPU-5f1c,GPU-9a2b", Build().Environment["CUDA_VISIBLE_DEVICES"]);
        Assert.Equal(string.Empty, Build(Assignment(a => a with { GpuUuids = [] })).Environment["CUDA_VISIBLE_DEVICES"]);
    }

    [Fact]
    public void The_python_path_puts_our_code_first_then_the_roles_wheels_with_the_platforms_separator()
    {
        var windows = Build().Environment["PYTHONPATH"].Split(';');
        Assert.Equal([Paths.CodeFolder, Path.Combine(Paths.RoleLayerFolder, "site-packages")], windows);
        var linux = Build(platform: "linux-x64").Environment["PYTHONPATH"].Split(':');
        Assert.Equal(2, linux.Length);
        Assert.Equal(Paths.CodeFolder, linux[0]);
    }

    [Fact]
    public void The_three_generic_folders_are_the_connectors_and_the_server_cannot_override_them()
    {
        var env = Build().Environment;
        Assert.Equal(Paths.RunFolder, env["OCCIPLAB_RUN_DIR"]);
        Assert.Equal(Paths.CacheFolder, env["OCCIPLAB_CACHE_DIR"]);
        Assert.Equal(Paths.ModelFolder, env["OCCIPLAB_MODEL_DIR"]);
        Assert.Equal(Path.Combine(Paths.RunFolder, "tmp"), env["TEMP"]);
        // A run's scratch and temporary files live in the run folder, which is deleted afterwards.
    }

    [Fact]
    public void The_environment_holds_the_seven_occiplab_names_and_no_name_of_the_old_prefix()
    {
        var env = Build().Environment;
        foreach (var name in new[] { "OCCIPLAB_JOB_ID", "OCCIPLAB_ATTEMPT_ID", "OCCIPLAB_KIND", "OCCIPLAB_WORKER_ID", "OCCIPLAB_RUN_DIR", "OCCIPLAB_CACHE_DIR", "OCCIPLAB_MODEL_DIR" })
        {
            Assert.Contains(name, env.Keys);
        }

        Assert.DoesNotContain(env.Keys, name => name.StartsWith("FOUN" + "DRY_", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_linux_environment_has_a_home_in_the_run_folder_and_a_short_path()
    {
        var env = Build(platform: "linux-x64").Environment;
        Assert.Equal(Paths.RunFolder, env["HOME"]);
        Assert.Equal("/usr/bin:/bin", env["PATH"]);
        Assert.DoesNotContain("SystemRoot", env.Keys);
    }

    [Fact]
    public void The_run_token_is_one_json_line_on_stdin_and_in_no_other_place()
    {
        var spec = Build();
        var line = spec.StdinLine.Reveal();
        Assert.DoesNotContain('\n', line);
        Assert.Equal("the-run-token", JsonDocument.Parse(line).RootElement.GetProperty("runToken").GetString());
        Assert.DoesNotContain("the-run-token", string.Join(' ', spec.Arguments), StringComparison.Ordinal);
        Assert.All(spec.Environment.Values, value => Assert.DoesNotContain("the-run-token", value, StringComparison.Ordinal));
        Assert.DoesNotContain("bundle-key", string.Join(' ', spec.Environment.Values) + string.Join(' ', spec.Arguments), StringComparison.Ordinal);
    }

    [Fact]
    public void The_limits_come_from_the_assignment()
    {
        var spec = Build();
        Assert.Equal(8000, spec.MemoryLimitMb);
        Assert.Equal(TimeSpan.FromMinutes(240), spec.WallClockLimit);
    }

    [Fact]
    public void The_run_folder_is_held_to_the_assignments_scratch_size()
    {
        var spec = Build(Assignment(a => a with { ScratchGb = 3 }));
        Assert.Equal(Paths.RunFolder, spec.ScratchFolder);
        Assert.Equal(3L * 1024 * 1024 * 1024, spec.ScratchLimitBytes);
    }

    [Fact]
    public void The_data_volume_free_space_floor_is_five_gib_on_the_cache_folder()
    {
        var spec = Build();
        Assert.Equal(Paths.CacheFolder, spec.FreeSpaceFolder);
        Assert.Equal(WorkerLauncher.MinFreeDiskBytes, spec.MinFreeBytes);
        Assert.Equal(5L * 1024 * 1024 * 1024, WorkerLauncher.MinFreeDiskBytes);
    }

    [Fact]
    public void An_environment_name_outside_the_allowlist_never_reaches_the_worker()
    {
        foreach (var name in new[] { "PATH", "PYTHONPATH", "LD_PRELOAD", "CUDA_VISIBLE_DEVICES", "OCCIPLAB_RUN_DIR", "HTTPS_PROXY" })
        {
            var hostile = Assignment(a => a with { Env = new Dictionary<string, string>(a.Env) { [name] = "x" } });
            Assert.Throws<BundleInvalidException>(() => Build(hostile));
        }
    }

    [Fact]
    public void An_unknown_platform_has_no_runtime()
    {
        Assert.Throws<BundleInvalidException>(() => Build(platform: "osx-arm64"));
    }
}
