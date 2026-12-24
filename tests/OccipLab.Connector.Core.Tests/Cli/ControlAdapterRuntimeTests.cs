using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Cli.Host;
using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Core.Tests.Runtime;
using OccipLab.Connector.Doctor;
using OccipLab.Connector.Http;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Runtime.Native;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The window's runtime downloads through the service (design 25 sections 3, 4.4 and 4.6): the status lists the runtimes and what is being fetched, the four
/// runtime operations call the manager, and a job's own download goes through it, so a paused download resumes for a job and a stop ends the waiting run.
/// </summary>
public sealed class ControlAdapterRuntimeTests : IDisposable
{
    private const long Mb = 1024 * 1024;
    private const long Gb = 1024 * Mb;
    private const string Credential = "cvfc_PL1.AG1.credential-value";
    private const string BundleKey = "bundle-key-value";
    private const string Attempt = "01J0000000000000000000ABCD";
    private const string Gpu1 = "GPU-5f1c2b3a-0000-4000-8000-000000000001";

    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeConnectorApi _api = new();
    private readonly FakeGpuProbe _rawProbe = new();
    private readonly CachedGpuProbe _probe;
    private readonly FakeRuntime _runtime = new();
    private readonly FakeConfigStore _configStore = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly FakeLog _log = new();
    private readonly FakeBundles _bundles = new();
    private readonly RuntimeDownloads _downloads;
    private readonly WorkLoop _loop;
    private readonly ControlAdapter _control;
    private readonly CancellationTokenSource _cts = new();

    public ControlAdapterRuntimeTests()
    {
        _secrets.Credential = new Secret(Credential);
        _rawProbe.Gpus.Add(FakeGpuProbe.Gpu(0, Gpu1, 24576, 20000));
        _probe = new CachedGpuProbe(_rawProbe, _clock);
        _configStore.Config = ConnectorConfig.Default with { ApiBaseUrl = "https://api.example.com", MachineName = "Desk PC" };
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "base", 3 * Gb, 200 * Mb, 10 * Mb, present: true);
        _downloads = new RuntimeDownloads(_bundles, _clock, "layers", _ => 500 * Gb, ["tracking", "training"], _log);
        _loop = new WorkLoop(_api, _probe, _runtime, new AssignmentValidator(), new FakePower(), _configStore, _secrets, "0.1.0", _log, _clock)
        {
            Downloads = _downloads,
        };
        _downloads.StopRun = attemptId => _loop.StopRun(attemptId, force: false);
        _control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_rawProbe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", new ApiAddress(new Uri("https://api.example.com")), development: false, _log, _clock, _downloads);
        _api.HeartbeatAnswer = _ => new HeartbeatResponse(
            "0.1.0", 25, 30, false, null, ["tracking.run"],
            new Dictionary<string, string> { ["tracking"] = "1.0.0", ["training"] = "1.0.0" });
    }

    public void Dispose()
    {
        _downloads.Dispose();
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }

    private static Assignment Run() =>
        new(
            JobId: "1001", AttemptId: Attempt, Kind: "tracking.run",
            Runtime: new RuntimeSpec("bundle", "tracking", "1.0.0", new string('a', 64), new Secret(BundleKey)),
            GpuUuids: [Gpu1], Limits: new RunLimits(240, 8000, 20),
            Env: new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = "1001", ["OCCIPLAB_ATTEMPT_ID"] = Attempt,
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
            RunToken: new Secret("run-token-value"), ScratchGb: 20, CancelGraceSeconds: 60);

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

    /// <summary>A fetch that reports <paramref name="first"/> bytes and then waits until released or cancelled.</summary>
    private (TaskCompletionSource Release, TaskCompletionSource Started) HoldFetch(long first)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bundles.OnFetch = async (role, version, progress, ct) =>
        {
            var total = _bundles.Presence[(role, version)].TotalMissingBytes;
            progress?.Report(new BundleProgress(first, total));
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            progress?.Report(new BundleProgress(total, total));
        };
        return (release, started);
    }

    private async Task ExpectAsync()
    {
        _downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.0.0", ["training"] = "1.0.0" });
        await _downloads.WaitForChecksAsync();
    }

    [Fact]
    public async Task The_status_lists_each_runtime_with_its_phase_and_what_is_being_fetched()
    {
        await ExpectAsync();
        var (release, started) = HoldFetch(300 * Mb);
        await _control.RuntimeDownloadAsync("tracking", CancellationToken.None);
        await started.Task;

        var status = await _control.GetStatusAsync(CancellationToken.None);

        var tracking = status.Runtimes!.Single(r => r.Role == "tracking");
        Assert.Equal((RuntimePhase.Downloading, "1.0.0", 300 * Mb), (tracking.Phase, tracking.Version, tracking.DoneBytes));
        Assert.Equal(3 * Gb + 110 * Mb, tracking.TotalBytes);
        Assert.Equal(RuntimePhase.Ready, status.Runtimes!.Single(r => r.Role == "training").Phase);
        Assert.Equal(new PreparingStatus("tracking", "1.0.0", 300, (int)((3 * Gb + 110 * Mb) >> 20)), status.Preparing);
        release.SetResult();
        await WaitUntilAsync(() => _downloads.GetStatuses().All(s => s.Phase == RuntimePhase.Ready));
        Assert.Null((await _control.GetStatusAsync(CancellationToken.None)).Preparing);
    }

    [Fact]
    public async Task The_four_operations_call_the_manager_and_a_refusal_comes_back_in_words()
    {
        await ExpectAsync();
        var (release, started) = HoldFetch(100 * Mb);

        await _control.RuntimeDownloadAsync("tracking", CancellationToken.None);
        await started.Task;
        await _control.RuntimePauseAsync("tracking", CancellationToken.None);
        Assert.Equal(RuntimePhase.Paused, _downloads.GetStatuses().Single(s => s.Role == "tracking").Phase);

        _bundles.OnFetch = (_, _, _, _) => Task.CompletedTask;
        await _control.RuntimeResumeAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => _downloads.GetStatuses().Single(s => s.Role == "tracking").Phase == RuntimePhase.Ready);

        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => _control.RuntimeStopAsync("tracking", CancellationToken.None));
        Assert.Equal("That runtime is already on this computer.", refused.Message);
        var unknown = await Assert.ThrowsAsync<ControlRefusedException>(() => _control.RuntimeDownloadAsync("segmentation", CancellationToken.None));
        Assert.Equal("That runtime is not offered for this computer.", unknown.Message);
        release.TrySetResult();
    }

    [Fact]
    public async Task A_stop_through_the_pipe_operation_deletes_the_roles_parts()
    {
        await ExpectAsync();
        var (_, started) = HoldFetch(100 * Mb);
        await _control.RuntimeDownloadAsync("tracking", CancellationToken.None);
        await started.Task;

        await _control.RuntimeStopAsync("tracking", CancellationToken.None);

        Assert.Equal(["code-tracking1.0.0", "role-tracking1.0.0"], _bundles.Deleted.Where(d => d != "base").Order().ToArray());
        Assert.Equal(RuntimePhase.Missing, (await _control.GetStatusAsync(CancellationToken.None)).Runtimes!.Single(r => r.Role == "tracking").Phase);
    }

    [Fact]
    public async Task A_status_holds_at_most_eight_runtimes_and_no_link_key_or_path()
    {
        var roles = Enumerable.Range(1, 12).Select(i => $"role-{i:00}").ToArray();
        foreach (var role in roles)
        {
            _bundles.Presence[(role, "1.0.0")] = FakeBundles.Of(role, "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        }

        var many = new RuntimeDownloads(_bundles, _clock, "layers", _ => 500 * Gb, roles, _log);
        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_rawProbe, _api, _secrets, _configStore, "0.1.0", _ => Task.FromResult(1L), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", new ApiAddress(new Uri("https://api.example.com")), development: false, _log, _clock, many);
        many.Expect(roles.ToDictionary(r => r, _ => "1.0.0"));
        await many.WaitForChecksAsync();

        var status = await control.GetStatusAsync(CancellationToken.None);

        Assert.Equal(ControlAdapter.MaxRuntimes, status.Runtimes!.Count);
        var text = JsonSerializer.Serialize(status, PipeJson.Options);
        Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sig=", text, StringComparison.Ordinal);
        Assert.DoesNotContain(BundleKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("layers", text, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) < PipeJson.MaxLineBytes / 2);
        many.Dispose();
    }

    [Fact]
    public async Task A_job_arriving_while_its_runtime_is_paused_resumes_it_and_pause_is_refused_while_the_job_waits_and_stop_ends_the_run_as_user_stopped()
    {
        await ExpectAsync();
        var (release, started) = HoldFetch(300 * Mb);
        await _control.RuntimeDownloadAsync("tracking", CancellationToken.None);
        await started.Task;
        await _control.RuntimePauseAsync("tracking", CancellationToken.None);
        Assert.Equal(RuntimePhase.Paused, _downloads.GetStatuses().Single(s => s.Role == "tracking").Phase);

        var (_, resumed) = HoldFetch(400 * Mb);
        _api.Assignments.Enqueue(Run());
        var done = _loop.RunAsync(_cts.Token);
        await resumed.Task;

        // The job joined the paused download and carried it on.
        var status = await _control.GetStatusAsync(CancellationToken.None);
        var tracking = status.Runtimes!.Single(r => r.Role == "tracking");
        Assert.Equal((RuntimePhase.Downloading, "tracking.run"), (tracking.Phase, tracking.WaitingJobKind));
        Assert.Equal(RunPhase.Preparing, status.Runs!.Single().Phase);
        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => _control.RuntimePauseAsync("tracking", CancellationToken.None));
        Assert.Equal("A job is waiting for this download, so it cannot be paused.", refused.Message);

        // The heartbeat of the run still fetching carries the real megabytes, even though the loop is inside the download.
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.ActiveHeartbeatSeconds + 1));
        await WaitUntilAsync(() => _api.Heartbeats.Any(h => h.Preparing is { DoneMb: 400 }));
        var heartbeat = _api.Heartbeats.Last(h => h.Preparing is { DoneMb: 400 }).Preparing!;
        Assert.Equal(("tracking", "1.0.0", (int)((3 * Gb + 110 * Mb) >> 20)), (heartbeat.Role, heartbeat.Version, heartbeat.TotalMb));

        // Stopping the download ends the waiting run through the loop's own stop: the server hears user_stopped.
        await _control.RuntimeStopAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => _api.Stopped.Count == 1);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        Assert.Empty(_api.Releases);
        Assert.Empty(_runtime.Started);
        Assert.Equal(RuntimePhase.Missing, _downloads.GetStatuses().Single(s => s.Role == "tracking").Phase);
        release.TrySetResult();
        await FinishAsync(done);
    }

    [Fact]
    public async Task A_job_for_a_runtime_that_has_to_be_downloaded_starts_its_worker_when_the_download_ends()
    {
        await ExpectAsync();
        var (release, started) = HoldFetch(300 * Mb);
        _api.Assignments.Enqueue(Run());
        var done = _loop.RunAsync(_cts.Token);
        await started.Task;
        Assert.Equal(RuntimePhase.Downloading, _downloads.GetStatuses().Single(s => s.Role == "tracking").Phase);
        Assert.Empty(_runtime.Started);

        release.SetResult();
        await WaitUntilAsync(() => _runtime.Started.Count == 1);

        Assert.Equal(RuntimePhase.Ready, _downloads.GetStatuses().Single(s => s.Role == "tracking").Phase);
        await FinishAsync(done);
    }

    [Fact]
    public async Task A_download_that_fails_is_tried_again_by_the_loop_and_the_run_is_released_when_every_try_fails()
    {
        await ExpectAsync();
        _bundles.OnFetch = (_, _, _, _) => throw new IOException("the connection dropped");
        _api.Assignments.Enqueue(Run());

        var done = _loop.RunAsync(_cts.Token);
        await WaitUntilAsync(() => _api.Releases.Count == 1);

        Assert.Equal(3, _bundles.Fetches.Count);
        Assert.Equal(RuntimePhase.Failed, _downloads.GetStatuses().Single(s => s.Role == "tracking").Phase);
        Assert.Empty(_runtime.Started);
        await FinishAsync(done);
    }

    [Fact]
    public async Task The_heartbeat_hands_the_expected_versions_to_the_manager_which_checks_them()
    {
        var done = _loop.RunAsync(_cts.Token);
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 1);
        await WaitUntilAsync(() => _downloads.GetStatuses().Count == 2);
        await _downloads.WaitForChecksAsync();

        var statuses = _downloads.GetStatuses();
        Assert.Equal([("tracking", RuntimePhase.Missing), ("training", RuntimePhase.Ready)], statuses.Select(s => (s.Role, s.Phase)));
        await FinishAsync(done);
    }

    [Fact]
    public async Task A_service_started_without_a_manager_still_says_the_operations_are_not_available()
    {
        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_rawProbe, _api, _secrets, _configStore, "0.1.0", _ => Task.FromResult(1L), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", new ApiAddress(new Uri("https://api.example.com")), development: false, _log, _clock);

        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => control.RuntimeDownloadAsync("tracking", CancellationToken.None));

        Assert.Equal("Runtime downloads are not available in this version.", refused.Message);
        Assert.Empty((await control.GetStatusAsync(CancellationToken.None)).Runtimes!);
        Assert.Null((await control.GetStatusAsync(CancellationToken.None)).Preparing);
    }

    [Fact]
    public async Task The_worst_case_status_with_non_ascii_text_stays_under_the_pipe_line_in_encoded_bytes()
    {
        var wide = new string('日', 80); // three bytes each as UTF-8, six when escaped
        _rawProbe.Gpus.Clear();
        for (var i = 0; i < 20; i++)
        {
            _rawProbe.Gpus.Add(FakeGpuProbe.Gpu(i, $"GPU-5f1c2b3a-0000-4000-8000-{i:000000000000}", 24576, 20000) with { Name = wide, Driver = new string('é', 64) });
        }

        var roles = Enumerable.Range(1, 10).Select(i => $"role-{i:00}").ToArray();
        _bundles.PresenceError = new OccipLab.Connector.Bundles.BundleInvalidException("bad");
        var many = new RuntimeDownloads(_bundles, _clock, "layers", _ => 500 * Gb, roles, _log);
        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_rawProbe, _api, _secrets, _configStore, "0.1.0", _ => Task.FromResult(1L), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", new ApiAddress(new Uri("https://api.example.com")), development: false, _log, _clock, many);
        many.Expect(roles.ToDictionary(r => r, _ => "1.0.0"));
        await many.WaitForChecksAsync();

        var status = await control.GetStatusAsync(CancellationToken.None);

        var line = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new PipeResponse(true, null, JsonSerializer.SerializeToElement(status, PipeJson.Options)), PipeJson.Options));
        Assert.True(line < PipeJson.MaxLineBytes, $"the answer was {line} bytes");
        Assert.Equal(ControlAdapter.MaxGpus, status.Gpus.Count);
        Assert.Equal(ControlAdapter.MaxRuntimes, status.Runtimes!.Count);
        Assert.All(status.Gpus, g => Assert.False(string.IsNullOrEmpty(g.Uuid)));
        many.Dispose();
    }

    [Fact]
    public async Task A_heartbeat_answer_without_bundles_does_not_stop_the_loop()
    {
        _api.HeartbeatAnswer = _ => new HeartbeatResponse("0.1.0", 25, 30, false, null, ["tracking.run"], null!);

        var done = _loop.RunAsync(_cts.Token);
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 1);
        _clock.Advance(TimeSpan.FromSeconds(31));
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 2);

        Assert.Empty(_log.Fatals);
        await FinishAsync(done);
    }
}
