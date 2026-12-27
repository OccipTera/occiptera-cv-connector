using System.Text;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;
using static OccipLab.Connector.Core.Tests.Fakes.TestHelpers;

namespace OccipLab.Connector.Core.Tests.Workloop;

public class WorkLoopTests : IDisposable
{
    private const string Credential = "cvfc_PL1.AG1.credential-value";
    private const string BundleKey = "bundle-key-value";
    private const string RunToken = "run-token-value";

    private readonly FakeClock _clock = new();
    private readonly FakeConnectorApi _api = new();
    private readonly FakeGpuProbe _probe = new();
    private readonly FakeRuntime _runtime = new();
    private readonly FakePower _power = new();
    private readonly FakeConfigStore _configStore = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly FakeLog _log = new();
    private readonly WorkLoop _loop;
    private readonly CancellationTokenSource _cts = new();

    public WorkLoopTests()
    {
        _secrets.Credential = new Secret(Credential);
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _configStore.Config = ConnectorConfig.Default with
        {
            ApiBaseUrl = "https://api.example.com",
            MachineName = "Desk PC",
            Concurrency = 1,
        };
        _loop = new WorkLoop(_api, _probe, _runtime, new AssignmentValidator(), _power, _configStore, _secrets, "0.1.0", _log, _clock);
    }

    public void Dispose()
    {
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }

    private static Assignment Assignment(Func<Assignment, Assignment>? change = null)
    {
        var assignment = new Assignment(
            JobId: "1001", AttemptId: "01J0000000000000000000ABCD", Kind: "tracking.run",
            Runtime: new RuntimeSpec("bundle", "tracking", "1.0.0", new string('a', 64), new Secret(BundleKey)),
            GpuUuids: ["GPU-1"], Limits: new RunLimits(240, 8000, 20),
            Env: new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = "1001", ["OCCIPLAB_ATTEMPT_ID"] = "01J0000000000000000000ABCD",
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
            RunToken: new Secret(RunToken), ScratchGb: 20, CancelGraceSeconds: 60);
        return change is null ? assignment : change(assignment);
    }

    private static Assignment CpuOnly() =>
        Assignment(a => a with
        {
            GpuUuids = [], JobId = "1002", AttemptId = "01J0000000000000000000CDEF",
            Env = new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = "1002", ["OCCIPLAB_ATTEMPT_ID"] = "01J0000000000000000000CDEF",
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
        });

    private Task RunLoop() => _loop.RunAsync(_cts.Token);

    /// <summary>
    /// Lets a loop that was told to stop finish: a worker that is still running is given its cancel grace on the fake clock, so the clock is
    /// moved until the loop is done (or the test is clearly stuck).
    /// </summary>
    private async Task CompleteAsync(Task done)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!done.IsCompleted)
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the loop did not stop in time");
            }

            _clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(5);
        }

        await done;
    }

    /// <summary>
    /// Advances the clock until the condition holds: the loop parks on a short idle tick after every tick, so a fixed
    /// advance can land exactly on one of those; a test then advances again and waits again.
    /// </summary>
    private async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the condition did not hold in time");
            }

            _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_machine_without_a_credential_does_not_call_the_api()
    {
        _secrets.Credential = null;
        await RunLoop();
        Assert.Empty(_api.Calls);
        Assert.Equal(LoopState.NotPaired, _loop.Snapshot.State);
    }

    [Fact]
    public async Task A_loop_told_the_machine_was_unpaired_stops_and_runs_again_after_a_new_pairing()
    {
        var first = RunLoop();
        await WaitUntilAsync(() => _loop.Snapshot.State == LoopState.Idle && _api.Calls.Any(c => c.Name == "next"));

        _secrets.Credential = null;
        _loop.ResetAfterUnpair();
        await CompleteAsync(first);

        Assert.Equal(LoopState.NotPaired, _loop.Snapshot.State);
        Assert.Null(_loop.Snapshot.LastError);
        var callsAfterFirst = _api.Calls.Count;

        // The host starts the loop again once a credential appears: the stop of the first run must not carry over.
        _secrets.Credential = new Secret(Credential);
        var second = RunLoop();
        await WaitUntilAsync(() => _api.Calls.Count > callsAfterFirst + 1 && _api.Calls.Skip(callsAfterFirst).Any(c => c.Name == "next"));

        Assert.False(second.IsCompleted);
        Assert.Equal(LoopState.Idle, _loop.Snapshot.State);

        _cts.Cancel();
        await CompleteAsync(second);
    }

    [Fact]
    public async Task A_revocation_that_arrives_after_an_unpairing_leaves_a_new_pairing_alone()
    {
        var newCredential = new Secret("cvfc_PL1.AG1.the-new-pairing");
        _api.HeartbeatAnswer = _ =>
        {
            // The person detached, and paired again, while this heartbeat was on its way; the server answers revoked for the old credential.
            _loop.ResetAfterUnpair();
            _secrets.Credential = newCredential;
            throw new ConnectorApiException(401, "connector.revoked", "the credential was revoked");
        };

        await RunLoop();

        Assert.Equal(0, _secrets.DeleteCount);
        Assert.Same(newCredential.Reveal(), _secrets.Credential?.Reveal());
        Assert.Null(_loop.Snapshot.LastError);
        Assert.Equal(LoopState.NotPaired, _loop.Snapshot.State);
    }

    [Fact]
    public async Task An_unpaired_loop_sends_no_last_heartbeat()
    {
        var done = RunLoop();
        await WaitUntilAsync(() => _loop.Snapshot.State == LoopState.Idle && _api.Calls.Any(c => c.Name == "next"));
        var before = _api.Heartbeats.Count;

        _loop.ResetAfterUnpair();
        await CompleteAsync(done);

        Assert.Equal(before, _api.Heartbeats.Count);
    }

    [Fact]
    public async Task A_run_held_when_the_machine_is_unpaired_is_ended_even_if_the_server_answers_revoked()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _api.StoppedError = new ConnectorApiException(401, "connector.revoked", "the credential was revoked");

        _loop.ResetAfterUnpair();
        _runtime.Processes[0].Exit(new ProcessExit(137, false, false, string.Empty));
        await CompleteAsync(done);

        Assert.Equal(LoopState.NotPaired, _loop.Snapshot.State);
        Assert.Null(_loop.Snapshot.LastError);
        Assert.Empty(_loop.Snapshot.Runs ?? []);
    }

    [Fact]
    public async Task A_revoked_heartbeat_deletes_the_credential_and_stops_the_loop()
    {
        _api.HeartbeatError = new ConnectorApiException(401, "connector.revoked", "the credential was revoked");
        var done = RunLoop();
        await WaitUntilAsync(() => done.IsCompleted);
        Assert.True(done.IsCompleted);
        Assert.Equal(1, _secrets.DeleteCount);
        Assert.Null(_secrets.Credential);
        Assert.Equal(LoopState.NeedsAttention, _loop.Snapshot.State);
        Assert.Empty(_api.Offers);
    }

    [Fact]
    public async Task A_revoked_flag_in_the_heartbeat_answer_deletes_the_credential_and_stops_the_loop()
    {
        _api.HeartbeatAnswer = _ => new HeartbeatResponse("0.1.0", 25, 30, true, null, ["tracking.run"], new Dictionary<string, string>());
        var done = RunLoop();
        await WaitUntilAsync(() => done.IsCompleted);
        Assert.Equal(1, _secrets.DeleteCount);
        Assert.Equal(LoopState.NeedsAttention, _loop.Snapshot.State);
        Assert.Empty(_api.Offers);
    }

    [Fact]
    public async Task An_update_required_message_stops_taking_work_but_keeps_heartbeating()
    {
        _api.HeartbeatAnswer = _ => new HeartbeatResponse("0.2.0", 25, 30, false, "update_required", ["tracking.run"], new Dictionary<string, string>());
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 3);
        Assert.Equal(LoopState.NeedsAttention, _loop.Snapshot.State);
        Assert.Empty(_api.Offers);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_426_from_the_long_poll_stops_taking_work_but_keeps_heartbeating()
    {
        _api.NextAssignmentError = new ConnectorApiException(426, "connector.update_required", "update the connector");
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 2);
        _clock.Advance(TimeSpan.FromSeconds(30 + 2 * WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 3);
        Assert.Equal(LoopState.NeedsAttention, _loop.Snapshot.State);
        Assert.Single(_api.Offers);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_paused_machine_only_heartbeats_and_never_offers()
    {
        _configStore.Config = _configStore.Config with { Paused = true };
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 3);
        Assert.Equal(LoopState.Paused, _loop.Snapshot.State);
        Assert.Empty(_api.Offers);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_machine_on_battery_without_permission_only_heartbeats()
    {
        _power.OnBattery = true;
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 3);
        Assert.Empty(_api.Offers);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_machine_on_battery_with_permission_takes_work()
    {
        _power.OnBattery = true;
        _configStore.Config = _configStore.Config with { PowerAllowOnBattery = true };
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        Assert.Single(_runtime.Started);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_offer_lists_only_the_gpus_allowed_by_config_and_above_the_vram_floor()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(1, "GPU-2", 24576, 500));
        _configStore.Config = _configStore.Config with { AllowedGpuUuids = ["GPU-1"] };
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        var offer = _api.Offers[0];
        Assert.Single(offer.FreeGpus);
        Assert.Equal("GPU-1", offer.FreeGpus[0].Uuid);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_gpu_below_the_vram_floor_is_not_offered()
    {
        _probe.Gpus[0] = FakeGpuProbe.Gpu(0, "GPU-1", 24576, 500);
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        Assert.Empty(_api.Offers[0].FreeGpus);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_offer_uses_the_setting_when_min_free_vram_is_set()
    {
        _probe.Gpus[0] = FakeGpuProbe.Gpu(0, "GPU-1", 24576, 3000);
        _configStore.Config = _configStore.Config with { MinFreeVramMb = 4096 };
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        Assert.Empty(_api.Offers[0].FreeGpus);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_offer_uses_one_gigabyte_when_min_free_vram_is_unset()
    {
        _probe.Gpus[0] = FakeGpuProbe.Gpu(0, "GPU-1", 24576, 500);
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        Assert.Empty(_api.Offers[0].FreeGpus);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_offer_narrows_the_server_kinds_with_the_config_workloads()
    {
        _configStore.Config = _configStore.Config with { Workloads = ["training.run"] };
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        Assert.Empty(_api.Offers[0].Kinds);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_null_assignment_loops_again_without_releasing()
    {
        _api.Assignments.Enqueue(null);
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _api.Offers.Count >= 2);
        Assert.Empty(_api.Releases);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_refused_assignment_is_released_with_the_validators_reason()
    {
        // The validator refuses an environment key outside the allowlist.
        var env = new Dictionary<string, string>(Assignment().Env) { ["EVIL"] = "1" };
        _api.Assignments.Enqueue(Assignment(a => a with { Env = env }));
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        Assert.Single(_api.Releases);
        var release = _api.Calls.Single(c => c.Name == "release").Argument;
        Assert.Equal(ReleaseReasons.RuntimeUnavailable, ((ReleaseRequest)release!).Reason);
        Assert.Empty(_runtime.Started);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_refused_assignment_names_a_gpu_that_was_not_offered()
    {
        _api.Assignments.Enqueue(Assignment(a => a with { GpuUuids = ["GPU-OTHER"] }));
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        var release = _api.Calls.Single(c => c.Name == "release").Argument;
        Assert.Equal(ReleaseReasons.GpuUnavailable, ((ReleaseRequest)release!).Reason);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_bundle_that_fails_three_downloads_is_released_as_download_failed()
    {
        _runtime.BundleFailuresBeforeSuccess = 3;
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        Assert.Equal(3, _runtime.EnsureCalls.Count);
        var release = _api.Calls.Single(c => c.Name == "release").Argument;
        Assert.Equal(ReleaseReasons.BundleDownloadFailed, ((ReleaseRequest)release!).Reason);
        Assert.Empty(_runtime.Started);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_bundle_that_succeeds_after_two_failures_starts_the_worker()
    {
        _runtime.BundleFailuresBeforeSuccess = 2;
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Started.Count >= 1);
        Assert.Equal(3, _runtime.EnsureCalls.Count);
        Assert.Empty(_api.Releases);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task An_invalid_bundle_is_released_as_invalid_after_one_try()
    {
        _runtime.BundleInvalid = new BundleInvalidException("the layer digest does not match");
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        Assert.Single(_runtime.EnsureCalls);
        var release = _api.Calls.Single(c => c.Name == "release").Argument;
        Assert.Equal(ReleaseReasons.BundleInvalid, ((ReleaseRequest)release!).Reason);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_worker_that_cannot_start_is_released_as_runtime_unavailable()
    {
        _runtime.StartError = new InvalidOperationException("the sandbox refused");
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        var release = _api.Calls.Single(c => c.Name == "release").Argument;
        Assert.Equal(ReleaseReasons.RuntimeUnavailable, ((ReleaseRequest)release!).Reason);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_gpu_that_is_taken_while_the_bundle_downloads_is_released_as_gpu_unavailable()
    {
        // The download runs long enough for the user to take the GPU: it ends only when the test ends it.
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.HangEnsure = download.Task;
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.EnsureCalls.Count >= 1);
        _probe.Gpus[0] = FakeGpuProbe.Gpu(0, "GPU-1", 24576, 100);
        download.SetResult();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        var release = _api.Calls.Single(c => c.Name == "release").Argument;
        Assert.Equal(ReleaseReasons.GpuUnavailable, ((ReleaseRequest)release!).Reason);
        Assert.Empty(_runtime.Started);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_clean_exit_sends_nothing_because_the_worker_already_reported()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(0, false, false, "done"));
        _clock.Advance(TimeSpan.FromSeconds(2 * WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 2);
        Assert.Empty(_api.Stopped);
        Assert.Empty(_api.Releases);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_non_zero_exit_is_reported_as_crashed_with_the_exit_code_and_a_bounded_tail()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        var tail = new string('x', 8000);
        _runtime.Processes[0].Exit(new ProcessExit(137, false, false, tail));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        var stopped = _api.Stopped.Single();
        Assert.Equal(StopReasons.Crashed, stopped.Reason);
        Assert.Equal(137, stopped.ExitCode);
        Assert.True(Encoding.UTF8.GetByteCount(stopped.LogTail) <= 4096);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_crash_puts_the_workers_last_output_in_the_connectors_own_log()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        var twoLines = string.Join(Environment.NewLine, "Traceback (most recent call last):", "ImportError: no module named x");
        _runtime.Processes[0].Exit(new ProcessExit(1, false, false, twoLines));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Contains(_log.Warnings, w => w.Contains("stopped without reporting: crashed", StringComparison.Ordinal)
            && w.Contains("ImportError: no module named x", StringComparison.Ordinal) && !w.Contains(Environment.NewLine, StringComparison.Ordinal));
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_finished_run_releases_its_process_so_the_run_folder_is_deleted()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(0, false, false, string.Empty));
        await WaitUntilAsync(() => _runtime.Processes[0].Disposed);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_process_killed_by_the_wall_clock_is_reported_as_timeout()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(1, true, false, "killed"));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.Timeout, _api.Stopped.Single().Reason);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_process_killed_for_its_disk_limit_is_reported_as_disk_limit_before_any_other_reason()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(1, true, true, "killed", DiskLimitExceeded: true));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.DiskLimit, _api.Stopped.Single().Reason);
        Assert.Equal("disk_limit", StopReasons.DiskLimit);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_process_that_ran_out_of_memory_is_reported_as_oom()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(137, false, true, "oom"));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.Oom, _api.Stopped.Single().Reason);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task After_begin_exit_a_late_assignment_is_put_back_and_no_worker_starts()
    {
        _loop.BeginExit();
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _loop.Snapshot.State != LoopState.NotPaired || _api.Calls.Count > 2);
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
            await Task.Delay(5);
        }

        Assert.Empty(_runtime.Processes);
        Assert.Empty(_api.Stopped);
        Assert.Empty(_loop.Snapshot.Runs ?? []);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task Exit_through_the_control_reports_the_run_as_user_stopped_before_the_host_is_asked_to_stop()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        var control = new OccipLab.Connector.Cli.Host.ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new OccipLab.Connector.Doctor.DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", new OccipLab.Connector.Http.ApiAddress(new Uri("https://api.example.com")), development: false, _log)
        {
            ShutdownAnswerDelay = TimeSpan.FromMilliseconds(10),
        };
        var stoppedAtHostStop = new TaskCompletionSource<int>();
        control.StopHost = () => stoppedAtHostStop.TrySetResult(_api.Stopped.Count);

        await control.ShutdownAsync(CancellationToken.None);
        // The worker leaves when asked to cancel.
        var deadline = Environment.TickCount64 + 5000;
        while (!stoppedAtHostStop.Task.IsCompleted && Environment.TickCount64 < deadline)
        {
            if (_loop.Snapshot.Runs?.Any(r => r.Stopping) == true)
            {
                _runtime.Processes[0].Exit(new ProcessExit(0, false, false, "stopped"));
            }

            _clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        Assert.True(stoppedAtHostStop.Task.IsCompleted, "the host was never asked to stop");
        Assert.Equal(1, await stoppedAtHostStop.Task);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        var refused = await Assert.ThrowsAsync<OccipLab.Connector.Ipc.ControlRefusedException>(() => control.GetStatusAsync(CancellationToken.None));
        Assert.Equal(OccipLab.Connector.Ipc.ControlMessages.ShuttingDown, refused.Message);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_run_stopped_from_the_tray_is_reported_as_user_stopped()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _loop.StopCurrentRun();
        _runtime.Processes[0].Exit(new ProcessExit(0, false, false, "stopped"));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_run_cancelled_by_the_loop_is_reported_as_cancelled()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _cts.Cancel();
        await CompleteAsync(done);
        Assert.Equal(StopReasons.Cancelled, _api.Stopped.Single().Reason);
    }

    [Fact]
    public async Task The_loop_holds_the_power_request_while_a_run_is_active()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        await WaitUntilAsync(() => _power.ActiveHolds >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(0, false, false, "done"));
        await WaitUntilAsync(() => _power.ActiveHolds == 0);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_heartbeat_reports_the_running_run_and_the_state()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 2);
        var heartbeat = _api.Heartbeats[^1];
        Assert.Equal("busy", heartbeat.Status);
        var running = heartbeat.Running.Single();
        Assert.Equal("1001", running.JobId);
        Assert.Equal("running", running.ContainerState);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_snapshot_never_holds_a_secret()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        var snapshot = _loop.Snapshot.ToString();
        Assert.DoesNotContain(Credential, snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(RunToken, snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(BundleKey, snapshot, StringComparison.Ordinal);
        Assert.Equal(LoopState.Busy, _loop.Snapshot.State);
        Assert.Equal("1001", _loop.Snapshot.CurrentRun!.JobId);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_loop_never_sends_a_secret_value_into_the_log()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(1, false, false, "traceback"));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        _cts.Cancel();
        await CompleteAsync(done);
        var all = string.Join("\n", _log.All);
        Assert.DoesNotContain(Credential, all, StringComparison.Ordinal);
        Assert.DoesNotContain(RunToken, all, StringComparison.Ordinal);
        Assert.DoesNotContain(BundleKey, all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_assignment_waits_while_the_first_run_is_busy()
    {
        _configStore.Config = _configStore.Config with { Concurrency = 1 };
        _api.Assignments.Enqueue(Assignment());
        _api.Assignments.Enqueue(Assignment(a => a with
        {
            JobId = "1003", AttemptId = "01J0000000000000000000FGHI",
            Env = new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = "1003", ["OCCIPLAB_ATTEMPT_ID"] = "01J0000000000000000000FGHI",
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
        }));
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        // Every slot is busy: the loop keeps heartbeating but makes no new offer, however long it waits.
        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(60));
            await Task.Delay(20);
        }

        Assert.Single(_api.Offers);
        Assert.Single(_runtime.Started);
        _runtime.Processes[0].Exit(new ProcessExit(0, false, false, "done"));
        await WaitUntilAsync(() => _runtime.Processes.Count >= 2);
        Assert.Equal(2, _runtime.Started.Count);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task Concurrency_two_runs_two_assignments_at_once()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(1, "GPU-2", 24576, 20000));
        _configStore.Config = _configStore.Config with { Concurrency = 2 };
        _api.Assignments.Enqueue(Assignment());
        _api.Assignments.Enqueue(Assignment(a => a with
        {
            JobId = "1003", AttemptId = "01J0000000000000000000FGHI",
            GpuUuids = ["GPU-2"],
            Env = new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = "1003", ["OCCIPLAB_ATTEMPT_ID"] = "01J0000000000000000000FGHI",
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
        }));
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _runtime.Processes.Count >= 2);
        Assert.Equal(2, _runtime.Started.Count);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_cpu_only_assignment_takes_a_slot_but_no_gpu()
    {
        _api.Assignments.Enqueue(CpuOnly());
        var done = RunLoop();
        try
        {
            await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        }
        catch (TimeoutException)
        {
            var releaseReason = _api.Calls.Where(c => c.Name == "release").Select(c => ((ReleaseRequest)c.Argument!).Reason).ToList();
            throw new TimeoutException($"procs={_runtime.Processes.Count} releases={_api.Releases.Count} reasons=[{string.Join(",", releaseReason)}] warnings=[{string.Join(" | ", _log.Warnings)}] state={_loop.Snapshot.State} err={_loop.Snapshot.LastError}");
        }
        Assert.Single(_runtime.Started);
        Assert.Empty(_runtime.Started[0].GpuUuids);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task Shutdown_gives_the_worker_its_cancel_grace_then_kills_the_tree()
    {
        _api.Assignments.Enqueue(Assignment()); // cancelGraceSeconds: 60
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _cts.Cancel();
        await CompleteAsync(done);
        Assert.True(_runtime.Processes[0].KillTreeCalled);
        Assert.Equal(StopReasons.Cancelled, _api.Stopped.Single().Reason);
    }

    [Fact]
    public async Task A_worker_that_exits_within_the_grace_is_not_killed()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        // The worker exits on its own before the grace runs out: no kill, and a clean exit sends nothing.
        _runtime.Processes[0].Exit(new ProcessExit(0, false, false, "graceful"));
        _cts.Cancel();
        await CompleteAsync(done);
        Assert.False(_runtime.Processes[0].KillTreeCalled);
        Assert.Empty(_api.Stopped);
    }

    [Fact]
    public async Task A_run_still_preparing_at_shutdown_is_released_as_connector_shutdown()
    {
        // The bundle download never finishes: it waits on the loop's token.
        _runtime.HangEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.EnsureCalls.Count >= 1);
        _cts.Cancel();
        await CompleteAsync(done);
        Assert.Contains(
            ReleaseReasons.ConnectorShutdown,
            _api.Calls.Where(c => c.Name == "release").Select(c => ((ReleaseRequest)c.Argument!).Reason));
    }

    [Fact]
    public async Task The_long_poll_wait_is_not_retried_and_the_loop_keeps_polling()
    {
        _api.Assignments.Enqueue(null);
        _api.Assignments.Enqueue(null);
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _api.Offers.Count >= 2);
        _clock.Advance(TimeSpan.FromSeconds(WorkLoop.IdleTickSeconds));
        await WaitUntilAsync(() => _api.Offers.Count >= 3);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_heartbeat_is_sent_on_a_state_change_and_not_before_the_interval()
    {
        _api.Assignments.Enqueue(null);
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        // start-up heartbeat + the one before the offer; the next one is 30 s away.
        var countAfterFirstTick = _api.Heartbeats.Count;
        _clock.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => _api.Offers.Count >= 2);
        Assert.Equal(countAfterFirstTick, _api.Heartbeats.Count);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_stop_from_the_tray_is_reported_at_once_and_a_worker_that_will_not_leave_is_killed_after_its_grace_without_a_second_report()
    {
        _api.Assignments.Enqueue(Assignment()); // cancelGraceSeconds: 60
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _loop.StopCurrentRun();
        // The server is told right away (it ends the run as cancelled and the worker finds its lease gone) ...
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        Assert.False(_runtime.Processes[0].KillTreeCalled);
        // ... and the worker still gets its grace before its tree is killed; nothing is reported twice.
        _clock.Advance(TimeSpan.FromSeconds(61));
        await WaitUntilAsync(() => _runtime.Processes[0].KillTreeCalled);
        _cts.Cancel();
        await CompleteAsync(done);
        Assert.Single(_api.Stopped);
    }

    [Fact]
    public async Task A_stop_while_the_bundle_is_still_downloading_is_reported_as_stopped_and_never_started()
    {
        _runtime.HangEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.EnsureCalls.Count >= 1);
        _loop.StopCurrentRun();
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        Assert.Empty(_runtime.Started);
        Assert.Empty(_api.Releases);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_reports_a_shutdown_sends_are_not_cancelled_by_the_shutdown()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _cts.Cancel();
        await CompleteAsync(done);
        // The stopped report of the run that was killed went out with a live token: with the loop's own (cancelled) one it would never reach the server.
        Assert.Single(_api.Stopped);
        Assert.All(_api.SettlementTokenWasCancelled, cancelled => Assert.False(cancelled));
    }

    [Fact]
    public async Task A_worker_gets_its_whole_grace_at_shutdown_before_it_is_killed()
    {
        _api.Assignments.Enqueue(Assignment()); // 60 s
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _cts.Cancel();
        await Task.Delay(100);
        _clock.Advance(TimeSpan.FromSeconds(30)); // half the grace
        await Task.Delay(100);
        Assert.False(_runtime.Processes[0].KillTreeCalled);
        Assert.False(done.IsCompleted);
        await CompleteAsync(done);
        Assert.True(_runtime.Processes[0].KillTreeCalled);
    }

    [Fact]
    public async Task What_an_exception_says_is_redacted_before_it_reaches_the_log_or_the_status()
    {
        _api.NextAssignmentError = new InvalidOperationException(
            "the call failed with eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJjb25uZWN0b3IifQ.c2lnbmF0dXJlLXZhbHVl and cvfc_PL1.AG1.abcdefghijklmnop");
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1 && _loop.Snapshot.LastError is not null);
        var text = (_loop.Snapshot.LastError ?? string.Empty) + string.Join(' ', _log.All);
        Assert.DoesNotContain("eyJhbGci", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefghijklmnop", text, StringComparison.Ordinal);
        Assert.Contains("<hidden>", text, StringComparison.Ordinal);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_stopped_report_for_a_run_the_server_already_ended_is_not_an_error()
    {
        _api.StoppedError = new ConnectorApiException(404, "http.404", "connector not found");
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        _runtime.Processes[0].Exit(new ProcessExit(1, false, false, "worker reported its own failure"));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        await WaitUntilAsync(() => _log.Infos.Any(i => i.Contains("had already ended on the server", StringComparison.Ordinal)));
        Assert.Empty(_log.Fatals);
        Assert.Null(_loop.Snapshot.LastError);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    // ----- the connector window's needs (design 25): GPUs turned off, per-run stop, a pause with an end, names and progress -----

    private const string SecondAttempt = "01J0000000000000000000FGHI";

    private static Assignment SecondRun() =>
        Assignment(a => a with
        {
            JobId = "1003", AttemptId = SecondAttempt, GpuUuids = ["GPU-2"],
            Env = new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = "1003", ["OCCIPLAB_ATTEMPT_ID"] = SecondAttempt,
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
        });

    /// <summary>Two machines' worth of work on one: two GPUs, two slots, both runs started.</summary>
    private async Task<Task> StartTwoRunsAsync()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(1, "GPU-2", 24576, 20000));
        _configStore.Config = _configStore.Config with { Concurrency = 2 };
        _api.Assignments.Enqueue(Assignment());
        _api.Assignments.Enqueue(SecondRun());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 2);
        return done;
    }

    [Fact]
    public async Task A_gpu_turned_off_is_never_in_an_offer()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(1, "GPU-2", 24576, 20000));
        _configStore.Config = _configStore.Config with { DisabledGpuUuids = ["gpu-1"] }; // the match ignores case
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        Assert.All(_api.Offers, o => Assert.Equal(["GPU-2"], o.FreeGpus.Select(g => g.Uuid)));
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task An_assignment_that_names_a_gpu_turned_off_is_released_and_never_started()
    {
        _configStore.Config = _configStore.Config with { DisabledGpuUuids = ["GPU-1"] };
        _api.Assignments.Enqueue(Assignment()); // names GPU-1
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        Assert.Equal(ReleaseReasons.GpuUnavailable, ((ReleaseRequest)_api.Calls.Single(c => c.Name == "release").Argument!).Reason);
        Assert.Empty(_runtime.Started);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_gpu_turned_off_while_the_runtime_downloads_releases_the_run_as_gpu_unavailable()
    {
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.HangEnsure = download.Task;
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.EnsureCalls.Count >= 1);

        // The GPU still has all its memory free: only the user's setting changed.
        _configStore.Config = _configStore.Config with { DisabledGpuUuids = ["GPU-1"] };
        download.SetResult();
        await WaitUntilAsync(() => _api.Releases.Count >= 1);
        Assert.Equal(ReleaseReasons.GpuUnavailable, ((ReleaseRequest)_api.Calls.Single(c => c.Name == "release").Argument!).Reason);
        Assert.Empty(_runtime.Started);
        Assert.Empty(_loop.Snapshot.Runs!);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_heartbeat_marks_a_gpu_turned_off_as_disabled_and_the_others_as_nothing()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(1, "GPU-2", 24576, 20000));
        _configStore.Config = _configStore.Config with { DisabledGpuUuids = ["GPU-2"] };
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 1);
        var gpus = _api.Heartbeats[0].Capabilities.Gpus;
        Assert.Null(gpus.Single(g => g.Uuid == "GPU-1").Disabled);
        Assert.True(gpus.Single(g => g.Uuid == "GPU-2").Disabled);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task Stopping_one_run_stops_only_that_run()
    {
        var done = await StartTwoRunsAsync();
        Assert.True(_loop.StopRun(Assignment().AttemptId, force: false));

        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        var runs = _loop.Snapshot.Runs!;
        Assert.True(runs.Single(r => r.AttemptId == Assignment().AttemptId).Stopping);
        Assert.False(runs.Single(r => r.AttemptId == SecondAttempt).Stopping);
        Assert.False(_runtime.Processes[1].KillTreeCalled);
        Assert.False(_runtime.Processes[1].Disposed);

        // The run that was stopped leaves when its worker does; the other goes on.
        _runtime.Processes[0].Exit(new ProcessExit(0, false, false, "stopped"));
        await WaitUntilAsync(() => _loop.Snapshot.Runs!.Count == 1);
        Assert.Equal(SecondAttempt, _loop.Snapshot.Runs![0].AttemptId);
        Assert.Single(_api.Stopped);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task Stopping_a_run_the_loop_does_not_hold_does_nothing()
    {
        var done = await StartTwoRunsAsync();
        Assert.False(_loop.StopRun("01J00000000000000000000NONE", force: true));
        Assert.Empty(_api.Stopped);
        Assert.All(_runtime.Processes, p => Assert.False(p.KillTreeCalled));
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_force_stop_reports_user_stopped_and_kills_the_tree_at_once_without_waiting_out_the_grace()
    {
        var done = await StartTwoRunsAsync();
        Assert.True(_loop.StopRun(Assignment().AttemptId, force: true));

        // No clock is moved: the grace (60 s) is not waited for.
        await WaitUntilAsync(() => _runtime.Processes[0].Disposed);
        Assert.True(_runtime.Processes[0].KillTreeCalled);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        Assert.False(_runtime.Processes[1].KillTreeCalled);
        Assert.Equal(SecondAttempt, _loop.Snapshot.Runs!.Single().AttemptId);
        _cts.Cancel();
        await CompleteAsync(done);
        Assert.Single(_api.Stopped, s => s.Reason == StopReasons.UserStopped);
    }

    [Fact]
    public async Task A_force_stop_pressed_while_the_grace_runs_ends_the_wait_and_reports_nothing_twice()
    {
        var done = await StartTwoRunsAsync();
        _loop.StopRun(Assignment().AttemptId, force: false);
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.False(_runtime.Processes[0].KillTreeCalled);

        _loop.StopRun(Assignment().AttemptId, force: true);
        await WaitUntilAsync(() => _runtime.Processes[0].KillTreeCalled);
        await WaitUntilAsync(() => _runtime.Processes[0].Disposed);
        Assert.Single(_api.Stopped);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_force_stop_of_a_run_still_fetching_its_runtime_is_settled_as_a_stop()
    {
        _runtime.HangEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.EnsureCalls.Count >= 1);
        Assert.False(_loop.Snapshot.Runs!.Single().Started);

        Assert.True(_loop.StopRun(Assignment().AttemptId, force: true));
        await WaitUntilAsync(() => _api.Stopped.Count >= 1);
        Assert.Equal(StopReasons.UserStopped, _api.Stopped.Single().Reason);
        Assert.Empty(_runtime.Started);
        Assert.Empty(_api.Releases);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_stop_all_the_tray_has_stops_every_run_without_force()
    {
        var done = await StartTwoRunsAsync();
        _loop.StopCurrentRun();
        await WaitUntilAsync(() => _api.Stopped.Count >= 2);
        Assert.All(_api.Stopped, s => Assert.Equal(StopReasons.UserStopped, s.Reason));
        Assert.All(_runtime.Processes, p => Assert.False(p.KillTreeCalled));
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_pause_with_an_end_takes_work_again_by_itself_once_the_time_has_passed()
    {
        var now = _clock.UtcNow;
        _configStore.Config = _configStore.Config with { Paused = true, PausedUntil = now.AddMinutes(10) };
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 2);
        Assert.Empty(_api.Offers);
        Assert.Equal(LoopState.Paused, _loop.Snapshot.State);

        _clock.Advance(TimeSpan.FromMinutes(11));
        await WaitUntilAsync(() => _api.Offers.Count >= 1);
        Assert.False(_configStore.Config.Paused);
        Assert.Null(_configStore.Config.PausedUntil);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task A_pause_without_an_end_stays_until_it_is_resumed()
    {
        _configStore.Config = _configStore.Config with { Paused = true };
        var done = RunLoop();
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 1);
        _clock.Advance(TimeSpan.FromDays(2));
        await WaitUntilAsync(() => _api.Heartbeats.Count >= 3);
        Assert.Empty(_api.Offers);
        Assert.True(_configStore.Config.Paused);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task The_heartbeat_names_the_runs_and_their_progress_for_the_window_and_follows_the_server_answer()
    {
        _api.HeartbeatAnswer = _ => new HeartbeatResponse(
            "0.1.0", 25, 30, false, null, ["tracking.run"], new Dictionary<string, string> { ["tracking"] = "1.0.0" },
            [new RunInfo(Assignment().AttemptId, "tracking.run", "Hive entrance", 62.5, "tracking", 1250, 2000)]);
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        await WaitUntilAsync(() => _loop.Snapshot.Runs!.Single().JobName is not null);

        var run = _loop.Snapshot.Runs!.Single();
        Assert.Equal("Hive entrance", run.JobName);
        Assert.Equal(62.5, run.Percent);
        Assert.Equal("tracking", run.Stage);
        Assert.Equal((1250, 2000), (run.CurrentFrame, run.TotalFrames));
        Assert.True(run.Started);
        Assert.Equal(["GPU-1"], run.GpuUuids);
        Assert.Equal(Assignment().AttemptId, _loop.Snapshot.CurrentRun!.AttemptId);

        // The server stops naming it (an API without the field, or the run ended there): the window falls back to the kind word.
        _api.HeartbeatAnswer = _ => new HeartbeatResponse("0.1.0", 25, 30, false, null, ["tracking.run"], new Dictionary<string, string> { ["tracking"] = "1.0.0" });
        var before = _api.Heartbeats.Count;
        await WaitUntilAsync(() => _api.Heartbeats.Count > before + 0 && _loop.Snapshot.Runs!.Single().JobName is null);
        _cts.Cancel();
        await CompleteAsync(done);
    }

    [Fact]
    public async Task While_a_run_is_active_the_heartbeat_comes_at_least_every_ten_seconds()
    {
        _api.Assignments.Enqueue(Assignment());
        var done = RunLoop();
        await WaitUntilAsync(() => _runtime.Processes.Count >= 1);
        var before = _api.Heartbeats.Count;

        // The server asked for 30 s; with a run active the interval is 10 s.
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(11));
            await WaitUntilAsync(() => _api.Heartbeats.Count > before + i);
        }

        Assert.True(_api.Heartbeats.Count >= before + 3);
        _cts.Cancel();
        await CompleteAsync(done);
    }
}
