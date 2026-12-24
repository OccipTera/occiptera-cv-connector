using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Cli.Host;
using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Doctor;
using OccipLab.Connector.Http;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// What the connector window reads and does through the service (design 25 sections 4.4 to 4.5): runs with their names and progress, the GPUs with their
/// state, a pause with an end, and the operations that act on one run or one GPU. The loop runs for real against fakes; the adapter shares its probe cache.
/// </summary>
public sealed class ControlAdapterWindowTests : IDisposable
{
    private const string Credential = "cvfc_PL1.AG1.credential-value";
    private const string RunToken = "run-token-value";
    private const string BundleKey = "bundle-key-value";
    private const string FirstAttempt = "01J0000000000000000000ABCD";
    private const string SecondAttempt = "01J0000000000000000000FGHI";
    private const string Gpu1 = "GPU-5f1c2b3a-0000-4000-8000-000000000001";
    private const string Gpu2 = "GPU-5f1c2b3a-0000-4000-8000-000000000002";

    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeConnectorApi _api = new();
    private readonly FakeGpuProbe _rawProbe = new();
    private readonly CachedGpuProbe _probe;
    private readonly FakeRuntime _runtime = new();
    private readonly FakePower _power = new();
    private readonly FakeConfigStore _configStore = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly FakeLog _log = new();
    private readonly WorkLoop _loop;
    private readonly ControlAdapter _control;
    private readonly CancellationTokenSource _cts = new();

    public ControlAdapterWindowTests()
    {
        _secrets.Credential = new Secret(Credential);
        _rawProbe.Gpus.Add(FakeGpuProbe.Gpu(0, Gpu1, 24576, 20000));
        _rawProbe.Gpus.Add(FakeGpuProbe.Gpu(1, Gpu2, 24576, 20000));
        _probe = new CachedGpuProbe(_rawProbe, _clock);
        _configStore.Config = ConnectorConfig.Default with { ApiBaseUrl = "https://api.example.com", MachineName = "Desk PC", Concurrency = 2 };
        _loop = new WorkLoop(_api, _probe, _runtime, new AssignmentValidator(), _power, _configStore, _secrets, "0.1.0", _log, _clock);
        _control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_rawProbe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", new ApiAddress(new Uri("https://api.example.com")), development: false, _log, _clock);
    }

    public void Dispose()
    {
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }

    private static Assignment Run(string job, string attempt, string gpu) =>
        new(
            JobId: job, AttemptId: attempt, Kind: "tracking.run",
            Runtime: new RuntimeSpec("bundle", "tracking", "1.0.0", new string('a', 64), new Secret(BundleKey)),
            GpuUuids: [gpu], Limits: new RunLimits(240, 8000, 20),
            Env: new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = job, ["OCCIPLAB_ATTEMPT_ID"] = attempt,
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
            RunToken: new Secret(RunToken), ScratchGb: 20, CancelGraceSeconds: 60);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the condition did not hold in time");
            }

            await Task.Delay(5);
        }
    }

    private async Task<Task> StartTwoRunsAsync()
    {
        _api.HeartbeatAnswer = _ => new HeartbeatResponse(
            "0.1.0", 25, 30, false, null, ["tracking.run"], new Dictionary<string, string> { ["tracking"] = "1.0.0" },
            [
                new RunInfo(FirstAttempt, "tracking.run", new string('N', 120), 62.5, "tracking", 1250, 2000),
                new RunInfo(SecondAttempt, "tracking.run", "Garden gate", null, null, null, null),
            ]);
        _api.Assignments.Enqueue(Run("1001", FirstAttempt, Gpu1));
        _api.Assignments.Enqueue(Run("1003", SecondAttempt, Gpu2));
        var done = _loop.RunAsync(_cts.Token);
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _runtime.Processes.Count >= 2);
        // A heartbeat after both runs started carries their names back.
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.ActiveHeartbeatSeconds + 1));
        await WaitUntilAsync(() => _loop.Snapshot.Runs!.All(r => r.JobName is not null));
        return done;
    }

    private async Task FinishAsync(Task done)
    {
        await _cts.CancelAsync();
        var deadline = Environment.TickCount64 + 5000;
        while (!done.IsCompleted && Environment.TickCount64 < deadline)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(5);
        }

        await done;
    }

    [Fact]
    public async Task The_status_lists_each_run_with_its_name_progress_and_the_gpu_it_holds()
    {
        var done = await StartTwoRunsAsync();

        var status = await _control.GetStatusAsync(CancellationToken.None);

        Assert.Equal(2, status.Runs!.Count);
        var first = status.Runs.Single(r => r.AttemptId == FirstAttempt);
        Assert.Equal(new string('N', ControlAdapter.MaxNameLength), first.JobName); // cut to 80
        Assert.Equal(62.5, first.Percent);
        Assert.Equal("tracking", first.Stage);
        Assert.Equal((1250, 2000), (first.CurrentFrame, first.TotalFrames));
        Assert.Equal(RunPhase.Running, first.Phase);
        Assert.Equal("tracking.run", first.Kind);
        var second = status.Runs.Single(r => r.AttemptId == SecondAttempt);
        Assert.Equal("Garden gate", second.JobName);
        Assert.Null(second.Percent);

        // The old tray and the command line still read the first run.
        Assert.Equal(62.5, status.CurrentRun!.ProgressPercent);
        Assert.Equal(new string('N', ControlAdapter.MaxNameLength), status.CurrentRun.JobName);
        Assert.Equal(["tracking.run", "tracking.run"], status.Gpus.Select(g => g.InUseBy));
        Assert.Equal([Gpu1, Gpu2], status.Gpus.Select(g => g.Uuid));
        Assert.All(status.Gpus, g => Assert.True(g.Enabled));
        Assert.Empty(status.Runtimes!);
        await FinishAsync(done);
    }

    [Fact]
    public async Task A_run_being_stopped_shows_as_stopping_and_a_gpu_turned_off_as_not_enabled()
    {
        var done = await StartTwoRunsAsync();
        await _control.SetGpuEnabledAsync(Gpu2, false, CancellationToken.None);
        Assert.True(await _control.StopRunAsync(FirstAttempt, force: false, CancellationToken.None));

        var status = await _control.GetStatusAsync(CancellationToken.None);

        Assert.Equal(RunPhase.Stopping, status.Runs!.Single(r => r.AttemptId == FirstAttempt).Phase);
        Assert.Equal(RunPhase.Running, status.Runs!.Single(r => r.AttemptId == SecondAttempt).Phase);
        Assert.False(status.Gpus.Single(g => g.Uuid == Gpu2).Enabled);
        Assert.True(status.Gpus.Single(g => g.Uuid == Gpu1).Enabled);
        await FinishAsync(done);
    }

    [Fact]
    public async Task A_run_that_is_not_held_here_is_refused_in_words_and_no_run_is_touched()
    {
        var done = await StartTwoRunsAsync();

        var refused = await Assert.ThrowsAsync<ControlRefusedException>(
            () => _control.StopRunAsync("01J00000000000000000000NONE", force: true, CancellationToken.None));

        Assert.Equal("That job is no longer running here.", refused.Message);
        Assert.Empty(_api.Stopped);
        Assert.All(_runtime.Processes, p => Assert.False(p.KillTreeCalled));
        await FinishAsync(done);
    }

    [Fact]
    public async Task Turning_a_gpu_off_and_on_changes_the_config_and_a_gpu_that_is_not_here_is_refused()
    {
        await _control.SetGpuEnabledAsync(Gpu1.ToUpperInvariant(), false, CancellationToken.None);
        Assert.Equal([Gpu1], _configStore.Config.DisabledGpuUuids);

        await _control.SetGpuEnabledAsync(Gpu1, false, CancellationToken.None); // twice is once
        Assert.Single(_configStore.Config.DisabledGpuUuids);
        await _control.SetGpuEnabledAsync(Gpu2, false, CancellationToken.None);
        await _control.SetGpuEnabledAsync(Gpu1, true, CancellationToken.None);
        Assert.Equal([Gpu2], _configStore.Config.DisabledGpuUuids);

        var saves = _configStore.SaveCount;
        var refused = await Assert.ThrowsAsync<ControlRefusedException>(
            () => _control.SetGpuEnabledAsync("GPU-00000000-0000-4000-8000-00000000dead", false, CancellationToken.None));
        Assert.Equal("That GPU is not on this computer.", refused.Message);
        Assert.Equal(saves, _configStore.SaveCount);
    }

    [Fact]
    public async Task A_pause_with_an_end_is_shown_with_the_end_and_is_over_when_the_time_passes()
    {
        var until = _clock.UtcNow.AddMinutes(30);
        await _control.PauseAsync(until, CancellationToken.None);

        var paused = await _control.GetStatusAsync(CancellationToken.None);
        Assert.True(paused.Paused);
        Assert.Equal(until, paused.PausedUntil);

        _clock.Advance(TimeSpan.FromMinutes(31));
        var over = await _control.GetStatusAsync(CancellationToken.None);
        Assert.False(over.Paused);
        Assert.Null(over.PausedUntil);
    }

    [Fact]
    public async Task A_pause_without_an_end_has_none_and_a_resume_clears_both()
    {
        await _control.PauseAsync(null, CancellationToken.None);
        var status = await _control.GetStatusAsync(CancellationToken.None);
        Assert.True(status.Paused);
        Assert.Null(status.PausedUntil);

        await _control.PauseAsync(_clock.UtcNow.AddHours(1), CancellationToken.None);
        await _control.ResumeAsync(CancellationToken.None);
        Assert.False(_configStore.Config.Paused);
        Assert.Null(_configStore.Config.PausedUntil);
    }

    [Fact]
    public async Task A_pause_that_ends_in_the_past_is_refused_and_changes_nothing()
    {
        var refused = await Assert.ThrowsAsync<ControlRefusedException>(
            () => _control.PauseAsync(_clock.UtcNow.AddMinutes(-1), CancellationToken.None));
        Assert.Contains("passed", refused.Message, StringComparison.Ordinal);
        Assert.False(_configStore.Config.Paused);
    }

    [Fact]
    public async Task Status_called_ten_times_in_one_second_probes_the_gpus_once()
    {
        for (var i = 0; i < 10; i++)
        {
            await _control.GetStatusAsync(CancellationToken.None);
            _clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(1, _rawProbe.ProbeCount);
    }

    [Theory]
    [InlineData("download")]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("stop")]
    public async Task The_runtime_operations_say_they_are_not_available_in_this_version(string which)
    {
        var call = which switch
        {
            "download" => _control.RuntimeDownloadAsync("tracking", CancellationToken.None),
            "pause" => _control.RuntimePauseAsync("tracking", CancellationToken.None),
            "resume" => _control.RuntimeResumeAsync("tracking", CancellationToken.None),
            _ => _control.RuntimeStopAsync("tracking", CancellationToken.None),
        };
        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => call);
        Assert.Equal("Runtime downloads are not available in this version.", refused.Message);
    }

    [Fact]
    public async Task A_status_with_runs_in_it_holds_no_credential_token_key_or_folder()
    {
        var done = await StartTwoRunsAsync();
        var status = await _control.GetStatusAsync(CancellationToken.None);

        var text = JsonSerializer.Serialize(status, PipeJson.Options);

        Assert.DoesNotContain(Credential, text, StringComparison.Ordinal);
        Assert.DoesNotContain(RunToken, text, StringComparison.Ordinal);
        Assert.DoesNotContain(BundleKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sig=", text, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) < PipeJson.MaxLineBytes / 2);
        await FinishAsync(done);
    }
}
