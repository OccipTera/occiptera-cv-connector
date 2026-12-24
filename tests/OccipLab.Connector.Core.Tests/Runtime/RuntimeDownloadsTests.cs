using OccipLab.Connector.Bundles;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// The native runtime as the manager sees it, controlled by a test: what each runtime holds, and how a fetch behaves (it runs until the test lets it go
/// or the token fires, reporting the bytes it is told to).
/// </summary>
internal sealed class FakeBundles : IRuntimeBundles
{
    public Dictionary<(string Role, string Version), BundlePresence> Presence { get; } = [];

    public List<(string Role, string Version)> PresenceCalls { get; } = [];

    public List<string> Deleted { get; } = [];

    public Exception? PresenceError { get; set; }

    /// <summary>What a fetch does; by default it completes at once.</summary>
    public Func<string, string, IProgress<BundleProgress>?, CancellationToken, Task> OnFetch { get; set; } = (_, _, _, _) => Task.CompletedTask;

    public List<(string Role, string Version)> Fetches { get; } = [];

    public Task<BundlePresence> GetPresenceAsync(string role, string version, CancellationToken cancellationToken)
    {
        PresenceCalls.Add((role, version));
        if (PresenceError is not null)
        {
            throw PresenceError;
        }

        return Task.FromResult(Presence.TryGetValue((role, version), out var presence)
            ? presence
            : throw new InvalidOperationException("no such bundle in the test"));
    }

    public async Task FetchAsync(string role, string version, IProgress<BundleProgress>? progress, CancellationToken cancellationToken)
    {
        lock (Fetches)
        {
            Fetches.Add((role, version));
        }

        await OnFetch(role, version, progress, cancellationToken).ConfigureAwait(false);
        Presence[(role, version)] = new BundlePresence(
            role, version, Presence[(role, version)].Layers.Select(l => l with { Present = true, PartialBytes = 0 }).ToList());
    }

    public void DeleteUnfinished(IEnumerable<string> layerSha256) => Deleted.AddRange(layerSha256);

    /// <summary>A runtime of a base layer shared between roles, a role layer and a code layer.</summary>
    public static BundlePresence Of(string role, string version, string baseSha, long baseSize, long roleSize, long codeSize, bool present = false) =>
        new(role, version,
        [
            new LayerPresence(baseSha, "base", baseSize, present, 0),
            new LayerPresence("role-" + role + version, "role", roleSize, present, 0),
            new LayerPresence("code-" + role + version, "code", codeSize, present, 0),
        ]);
}

public sealed class RuntimeDownloadsTests : IDisposable
{
    private const long Mb = 1024 * 1024;
    private const long Gb = 1024 * Mb;

    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeBundles _bundles = new();
    private readonly FakeLog _log = new();
    private readonly List<string> _stopped = [];
    private long _free = 500 * Gb;
    private RuntimeDownloads _downloads;

    public RuntimeDownloadsTests()
    {
        _downloads = Create(RuntimeDownloads.MaxConcurrent);
    }

    private RuntimeDownloads Create(int maxConcurrent, params string[] roles) =>
        new(_bundles, _clock, Path.Combine(Path.GetTempPath(), "fc-layers-never-used"), _ => _free, roles.Length > 0 ? roles : ["tracking", "training"], _log,
            maxConcurrent: maxConcurrent)
        {
            StopRun = attemptId =>
            {
                _stopped.Add(attemptId);
                return true;
            },
        };

    public void Dispose() => _downloads.Dispose();

    private async Task ExpectAsync(params (string Role, string Version)[] expected)
    {
        _downloads.Expect(expected.ToDictionary(e => e.Role, e => e.Version));
        await _downloads.WaitForChecksAsync();
    }

    private RuntimeStatus Status(string role) => _downloads.GetStatuses().Single(s => s.Role == role);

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

    /// <summary>A fetch that reports <paramref name="first"/> bytes and then waits for the test (or a cancel) before it ends.</summary>
    private (TaskCompletionSource Release, TaskCompletionSource Started) HoldFetch(string role, long first)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = _bundles.OnFetch;
        _bundles.OnFetch = async (r, v, progress, ct) =>
        {
            if (r != role)
            {
                await previous(r, v, progress, ct);
                return;
            }

            var total = _bundles.Presence[(r, v)].TotalMissingBytes;
            progress?.Report(new BundleProgress(first, total));
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            progress?.Report(new BundleProgress(total, total));
        };
        return (release, started);
    }

    [Fact]
    public async Task A_runtime_that_is_not_here_is_missing_with_its_size_and_one_that_is_here_is_ready()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "2.0.0")] = FakeBundles.Of("training", "2.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb, present: true);

        await ExpectAsync(("tracking", "1.0.0"), ("training", "2.0.0"));

        var tracking = Status("tracking");
        Assert.Equal((RuntimePhase.Missing, "1.0.0"), (tracking.Phase, tracking.Version));
        Assert.Equal(3 * Gb + 110 * Mb, tracking.MissingBytes);
        Assert.Equal(0, tracking.DoneBytes);
        var training = Status("training");
        Assert.Equal(RuntimePhase.Ready, training.Phase);
        Assert.Equal(0, training.MissingBytes);
        Assert.Equal(["tracking", "training"], _downloads.GetStatuses().Select(s => s.Role));
        Assert.Null(_downloads.GetActivePreparing());
    }

    [Fact]
    public async Task A_role_the_machine_does_not_run_is_ignored_and_an_unknown_role_is_refused_in_words()
    {
        await ExpectAsync(("segmentation", "1.0.0"));

        Assert.Empty(_downloads.GetStatuses());
        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.DownloadAsync("tracking", CancellationToken.None));
        Assert.Equal("That runtime is not offered for this computer.", refused.Message);
        await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.PauseAsync("nope", CancellationToken.None));
        await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.ResumeAsync("nope", CancellationToken.None));
        await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.StopAsync("nope", CancellationToken.None));
    }

    [Fact]
    public async Task A_download_goes_from_missing_to_downloading_to_ready_with_progress_a_speed_and_the_heartbeat_megabytes()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var total = 3 * Gb + 110 * Mb;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bundles.OnFetch = async (_, _, progress, ct) =>
        {
            progress!.Report(new BundleProgress(0, total));
            _clock.Advance(TimeSpan.FromSeconds(2));
            progress.Report(new BundleProgress(200 * Mb, total));
            reported.SetResult();
            await gate.Task.WaitAsync(ct);
            progress.Report(new BundleProgress(total, total));
        };

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await reported.Task;

        var during = Status("tracking");
        Assert.Equal(RuntimePhase.Downloading, during.Phase);
        Assert.Equal((200 * Mb, total), (during.DoneBytes, during.TotalBytes));
        Assert.Equal(total - 200 * Mb, during.MissingBytes);
        Assert.Equal(100 * Mb, during.BytesPerSecond); // 200 MB in 2 s on the injected clock
        Assert.Equal(new PreparingStatus("tracking", "1.0.0", 200, (int)(total >> 20)), _downloads.GetActivePreparing());
        Assert.Equal(_downloads.GetActivePreparing(), _downloads.GetProgress("tracking"));
        Assert.Null(_downloads.GetProgress("training"));

        // Every byte is here and the layers are being checked: the window says Verifying.
        gate.SetResult();
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
        var done = Status("tracking");
        Assert.Equal((total, 0L, 0L), (done.DoneBytes, done.MissingBytes, done.BytesPerSecond));
        Assert.Null(_downloads.GetActivePreparing());
    }

    [Fact]
    public async Task When_every_byte_is_here_and_the_layers_are_being_checked_the_phase_is_verifying()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var total = 3 * Gb + 110 * Mb;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bundles.OnFetch = async (_, _, progress, ct) =>
        {
            progress!.Report(new BundleProgress(total, total));
            reported.SetResult();
            await gate.Task.WaitAsync(ct);
        };

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await reported.Task;

        Assert.Equal(RuntimePhase.Verifying, Status("tracking").Phase);
        gate.SetResult();
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
    }

    [Fact]
    public async Task The_speed_is_an_average_over_five_seconds_and_falls_to_nothing_when_the_bytes_stop()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var total = 3 * Gb + 110 * Mb;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bundles.OnFetch = async (_, _, progress, ct) =>
        {
            // 10 MB every second for ten seconds, then nothing.
            for (var second = 1; second <= 10; second++)
            {
                _clock.Advance(TimeSpan.FromSeconds(1));
                progress!.Report(new BundleProgress(second * 10 * Mb, total));
            }

            steady.SetResult();
            await release.Task.WaitAsync(ct);
        };

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await steady.Task;
        Assert.Equal(10 * Mb, Status("tracking").BytesPerSecond);

        _clock.Advance(TimeSpan.FromSeconds(5)); // five quiet seconds: the last five seconds held nothing
        Assert.Equal(0, Status("tracking").BytesPerSecond);

        release.SetResult();
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
    }

    [Fact]
    public async Task With_one_place_the_second_download_is_queued_until_the_first_ends()
    {
        _downloads.Dispose();
        _downloads = Create(maxConcurrent: 1);
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "base", 3 * Gb, 200 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"));
        var (release, started) = HoldFetch("tracking", 10 * Mb);

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await started.Task;
        await _downloads.DownloadAsync("training", CancellationToken.None);

        Assert.Equal(RuntimePhase.Downloading, Status("tracking").Phase);
        Assert.Equal(RuntimePhase.Queued, Status("training").Phase);
        Assert.Equal([("tracking", "1.0.0")], _bundles.Fetches);

        release.SetResult();
        await WaitUntilAsync(() => Status("training").Phase == RuntimePhase.Ready);
        Assert.Equal(RuntimePhase.Ready, Status("tracking").Phase);
        Assert.Equal([("tracking", "1.0.0"), ("training", "1.0.0")], _bundles.Fetches);
    }

    [Fact]
    public async Task Two_runtimes_download_at_the_same_time()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "base", 3 * Gb, 200 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"));
        var (releaseTracking, trackingStarted) = HoldFetch("tracking", 10 * Mb);
        var (releaseTraining, trainingStarted) = HoldFetch("training", 20 * Mb);

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await _downloads.DownloadAsync("training", CancellationToken.None);
        await trackingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await trainingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RuntimePhase.Downloading, Status("tracking").Phase);
        Assert.Equal(RuntimePhase.Downloading, Status("training").Phase);
        Assert.Equal(10 * Mb, Status("tracking").DoneBytes);
        Assert.Equal(20 * Mb, Status("training").DoneBytes);

        // Pausing one leaves the other running.
        await _downloads.PauseAsync("tracking", CancellationToken.None);
        Assert.Equal(RuntimePhase.Paused, Status("tracking").Phase);
        Assert.Equal(RuntimePhase.Downloading, Status("training").Phase);
        releaseTraining.SetResult();
        await WaitUntilAsync(() => Status("training").Phase == RuntimePhase.Ready);
        releaseTracking.TrySetResult();
    }

    [Fact]
    public async Task A_third_download_waits_until_a_place_is_free()
    {
        _downloads.Dispose();
        _downloads = Create(maxConcurrent: 2, "tracking", "training", "segmentation");
        foreach (var role in new[] { "tracking", "training", "segmentation" })
        {
            _bundles.Presence[(role, "1.0.0")] = FakeBundles.Of(role, "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        }

        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"), ("segmentation", "1.0.0"));
        var (releaseTracking, trackingStarted) = HoldFetch("tracking", Mb);
        var (_, trainingStarted) = HoldFetch("training", Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await _downloads.DownloadAsync("training", CancellationToken.None);
        await trackingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await trainingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await _downloads.DownloadAsync("segmentation", CancellationToken.None);

        Assert.Equal(RuntimePhase.Queued, Status("segmentation").Phase);
        releaseTracking.SetResult();
        await WaitUntilAsync(() => Status("segmentation").Phase == RuntimePhase.Ready);
    }

    [Fact]
    public async Task The_download_a_job_waits_for_is_the_one_the_heartbeat_reports()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "base", 3 * Gb, 200 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"));
        var (_, trackingStarted) = HoldFetch("tracking", 10 * Mb);
        var (_, trainingStarted) = HoldFetch("training", 20 * Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await trackingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var job = _downloads.EnsureForRunAsync("training", "1.0.0", "01J1ATTEMPT", "training.run", CancellationToken.None);
        await trainingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("training", _downloads.GetActivePreparing()?.Role);
        Assert.Equal("tracking", _downloads.GetProgress("tracking")?.Role);
        _downloads.Dispose(); // ends the held fetches
        await Record.ExceptionAsync(() => job);
    }

    [Fact]
    public async Task A_job_waiting_for_a_role_starts_before_a_download_queued_earlier()
    {
        _downloads.Dispose();
        _downloads = Create(maxConcurrent: 1, "tracking", "training", "segmentation");
        foreach (var role in new[] { "tracking", "training", "segmentation" })
        {
            _bundles.Presence[(role, "1.0.0")] = FakeBundles.Of(role, "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        }

        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"), ("segmentation", "1.0.0"));
        var (releaseTracking, trackingStarted) = HoldFetch("tracking", Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await trackingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _downloads.DownloadAsync("training", CancellationToken.None); // queued first
        var job = _downloads.EnsureForRunAsync("segmentation", "1.0.0", "01J1ATTEMPT", "segmentation.run", CancellationToken.None); // queued second, a job waits

        releaseTracking.SetResult();
        await job.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([("tracking", "1.0.0"), ("segmentation", "1.0.0")], _bundles.Fetches.Take(2));
    }

    [Fact]
    public async Task Free_space_counts_what_the_other_running_download_still_needs()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _free = 14 * Gb; // enough for one (about 11.2 GB), not for both (about 17.4 GB)
        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"));
        var (_, started) = HoldFetch("tracking", 10 * Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.DownloadAsync("training", CancellationToken.None));

        Assert.StartsWith("Not enough disk space", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_api_error_says_the_server_could_not_be_reached_logs_the_real_exception_and_a_retry_succeeds()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var fail = true;
        _bundles.OnFetch = (_, _, _, _) => fail
            ? throw new OccipLab.Connector.Api.ConnectorApiException(503, "api.unavailable", "the server is busy")
            : Task.CompletedTask;

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Failed);

        Assert.Equal(
            "The OccipLab server did not answer the request for the download. Check the connection, then try again.",
            Status("tracking").Problem);
        Assert.Contains(_log.Warnings, w => w.Contains("ConnectorApiException", StringComparison.Ordinal) && w.Contains("503", StringComparison.Ordinal));

        fail = false;
        await _downloads.DownloadAsync("tracking", CancellationToken.None); // a retry takes the same path as a resume
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
        Assert.Null(Status("tracking").Problem);
    }

    [Fact]
    public async Task A_locked_download_folder_and_an_unknown_failure_are_named()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        Exception error = new UnauthorizedAccessException("denied");
        _bundles.OnFetch = (_, _, _, _) => throw error;

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Failed);
        Assert.StartsWith("The connector cannot write to its download folder.", Status("tracking").Problem, StringComparison.Ordinal);

        error = new FormatException("odd");
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").Problem?.Contains("FormatException", StringComparison.Ordinal) == true);
        Assert.Equal(RuntimePhase.Failed, Status("tracking").Phase);
    }

    [Fact]
    public async Task Pause_keeps_the_parts_and_resume_goes_on_from_what_was_fetched_without_deleting_anything()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var (release, started) = HoldFetch("tracking", 500 * Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await started.Task;

        await _downloads.PauseAsync("tracking", CancellationToken.None);

        var paused = Status("tracking");
        Assert.Equal(RuntimePhase.Paused, paused.Phase);
        Assert.Equal(500 * Mb, paused.DoneBytes); // what was fetched stays on the screen
        Assert.Equal(0, paused.BytesPerSecond);
        Assert.Empty(_bundles.Deleted);
        Assert.Null(_downloads.GetActivePreparing());

        // Pausing a paused download changes nothing.
        await _downloads.PauseAsync("tracking", CancellationToken.None);
        Assert.Equal(RuntimePhase.Paused, Status("tracking").Phase);

        _bundles.OnFetch = (_, _, _, _) => Task.CompletedTask;
        await _downloads.ResumeAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
        Assert.Equal(2, _bundles.Fetches.Count);
        release.TrySetResult();
    }

    [Fact]
    public async Task Pause_and_stop_say_so_in_words_when_nothing_is_downloading_and_download_says_so_when_it_is_here()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb, present: true);
        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"));

        var pause = await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.PauseAsync("tracking", CancellationToken.None));
        Assert.Equal("That runtime is not being downloaded.", pause.Message);
        var download = await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.DownloadAsync("training", CancellationToken.None));
        Assert.Equal("That runtime is already on this computer.", download.Message);
        await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.StopAsync("training", CancellationToken.None));
    }

    [Fact]
    public async Task Stop_deletes_the_roles_unfinished_parts_but_not_the_base_layer_another_queued_role_needs()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "shared-base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "shared-base", 3 * Gb, 200 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"), ("training", "1.0.0"));
        var (release, started) = HoldFetch("tracking", 700 * Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await started.Task;
        await _downloads.DownloadAsync("training", CancellationToken.None); // queued behind it, and it needs the same base layer
        var (releaseTraining, _) = HoldFetch("training", Mb); // when the stop lets it start, it holds the base layer until the test ends

        await _downloads.StopAsync("tracking", CancellationToken.None);

        Assert.Equal(["code-tracking1.0.0", "role-tracking1.0.0"], _bundles.Deleted.Order().ToArray());
        Assert.DoesNotContain("shared-base", _bundles.Deleted);
        Assert.Equal(RuntimePhase.Missing, Status("tracking").Phase);
        Assert.Equal(0, Status("tracking").DoneBytes);
        // The queued role takes its turn.
        await WaitUntilAsync(() => Status("training").Phase == RuntimePhase.Downloading);
        releaseTraining.TrySetResult();
        release.TrySetResult();
    }

    [Fact]
    public async Task Stop_of_a_role_nothing_else_needs_deletes_every_unfinished_layer_of_it_and_never_a_finished_one()
    {
        var layers = new BundlePresence("tracking", "1.0.0",
        [
            new LayerPresence("done-base", "base", 3 * Gb, Present: true, 0),
            new LayerPresence("half-role", "role", 100 * Mb, Present: false, 40 * Mb),
            new LayerPresence("not-started-code", "code", 10 * Mb, Present: false, 0),
        ]);
        _bundles.Presence[("tracking", "1.0.0")] = layers;
        await ExpectAsync(("tracking", "1.0.0"));
        Assert.Equal(40 * Mb, Status("tracking").DoneBytes); // a part left by an earlier run is counted

        await _downloads.StopAsync("tracking", CancellationToken.None);

        Assert.Equal(["half-role", "not-started-code"], _bundles.Deleted.Order().ToArray());
    }

    [Fact]
    public async Task A_job_that_needs_a_paused_runtime_resumes_it_and_pause_is_refused_while_the_job_waits()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var (release, started) = HoldFetch("tracking", 300 * Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await started.Task;
        await _downloads.PauseAsync("tracking", CancellationToken.None);
        Assert.Equal(RuntimePhase.Paused, Status("tracking").Phase);

        var (release2, started2) = HoldFetch("tracking", 300 * Mb);
        var job = _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JATTEMPT", "tracking.run", CancellationToken.None);
        await started2.Task;

        var waiting = Status("tracking");
        Assert.Equal(RuntimePhase.Downloading, waiting.Phase);
        Assert.Equal("tracking.run", waiting.WaitingJobKind);
        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.PauseAsync("tracking", CancellationToken.None));
        Assert.Equal("A job is waiting for this download, so it cannot be paused.", refused.Message);
        Assert.Equal(RuntimePhase.Downloading, Status("tracking").Phase);

        release2.SetResult();
        await job.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RuntimePhase.Ready, Status("tracking").Phase);
        Assert.Null(Status("tracking").WaitingJobKind);
        release.TrySetResult();
    }

    [Fact]
    public async Task A_job_joins_the_download_the_user_started_instead_of_starting_another()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var (release, started) = HoldFetch("tracking", 300 * Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await started.Task;

        var job = _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JATTEMPT", "tracking.run", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").WaitingJobKind is not null);
        Assert.False(job.IsCompleted);
        release.SetResult();
        await job.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(_bundles.Fetches);
    }

    [Fact]
    public async Task Stop_while_a_job_waits_ends_that_run_as_a_stop_then_cancels_the_download_and_the_job_sees_a_cancel()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var (_, started) = HoldFetch("tracking", 300 * Mb);
        using var runToken = new CancellationTokenSource();
        var downloads = _downloads;
        downloads.StopRun = attemptId =>
        {
            _stopped.Add(attemptId);
            runToken.Cancel(); // what the loop's StopRun does to the run's own token
            return true;
        };
        var job = downloads.EnsureForRunAsync("tracking", "1.0.0", "01JATTEMPT", "tracking.run", runToken.Token);
        await started.Task;

        await downloads.StopAsync("tracking", CancellationToken.None);

        Assert.Equal(["01JATTEMPT"], _stopped);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        Assert.Equal(RuntimePhase.Missing, Status("tracking").Phase);
        Assert.Contains("role-tracking1.0.0", _bundles.Deleted);
        Assert.Null(Status("tracking").WaitingJobKind);
    }

    [Fact]
    public async Task A_job_for_a_runtime_that_is_here_returns_at_once_and_a_second_job_for_a_missing_one_waits_for_the_first_download()
    {
        _bundles.Presence[("training", "1.0.0")] = FakeBundles.Of("training", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb, present: true);
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("training", "1.0.0"), ("tracking", "1.0.0"));

        await _downloads.EnsureForRunAsync("training", "1.0.0", "01JONE", "training.run", CancellationToken.None);
        Assert.Equal([("training", "1.0.0")], _bundles.Fetches); // the native runtime still makes the bundle ready for the start

        var (release, started) = HoldFetch("tracking", 100 * Mb);
        var first = _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JTWO", "tracking.run", CancellationToken.None);
        await started.Task;
        var second = _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JTHREE", "tracking.run", CancellationToken.None);
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, _bundles.Fetches.Count(f => f.Role == "tracking"));
    }

    [Fact]
    public async Task A_failed_download_shows_a_sentence_without_the_cause_and_the_job_gets_the_real_exception()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        _bundles.OnFetch = (_, _, _, _) => throw new HttpRequestException("https://blob.example.com/x?sig=SECRETSIG refused");

        var job = Assert.ThrowsAsync<HttpRequestException>(
            () => _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JATTEMPT", "tracking.run", CancellationToken.None));
        await job;

        var failed = Status("tracking");
        Assert.Equal(RuntimePhase.Failed, failed.Phase);
        Assert.Equal("The download was interrupted. Check the connection, then try again.", failed.Problem);
        Assert.DoesNotContain("SECRETSIG", failed.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain(_log.All, line => line.Contains("SECRETSIG", StringComparison.Ordinal));

        // A retry (the loop's next try, or the person's Resume) queues it again.
        _bundles.OnFetch = (_, _, _, _) => Task.CompletedTask;
        await _downloads.ResumeAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
        Assert.Null(Status("tracking").Problem);
    }

    [Fact]
    public async Task A_runtime_that_fails_its_safety_check_says_so_and_a_job_gets_the_invalid_exception()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        _bundles.OnFetch = (_, _, _, _) => throw new BundleInvalidException("the layer's digest does not match");

        await Assert.ThrowsAsync<BundleInvalidException>(
            () => _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JATTEMPT", null, CancellationToken.None));

        Assert.Equal("The runtime did not pass its safety check, so it was discarded. Try the download again.", Status("tracking").Problem);
    }

    [Theory]
    [InlineData(10, 25)] // 10 GB missing: twice that plus 5 GB
    [InlineData(1, 7)]
    public async Task Not_enough_disk_space_refuses_the_start_with_the_amount_needed(int missingGb, int neededGb)
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", missingGb * Gb, 0, 0);
        await ExpectAsync(("tracking", "1.0.0"));
        _free = neededGb * Gb - 1;

        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.DownloadAsync("tracking", CancellationToken.None));

        Assert.Equal($"Not enough disk space: about {neededGb} GB free is needed.", refused.Message);
        Assert.Equal(RuntimePhase.Missing, Status("tracking").Phase);
        Assert.Empty(_bundles.Fetches);

        _free = neededGb * Gb; // exactly enough
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
    }

    [Fact]
    public async Task A_job_for_a_runtime_that_does_not_fit_on_the_disk_fails_with_the_sentence()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 10 * Gb, 0, 0);
        await ExpectAsync(("tracking", "1.0.0"));
        _free = 20 * Gb;

        var error = await Assert.ThrowsAsync<IOException>(
            () => _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JATTEMPT", "tracking.run", CancellationToken.None));

        Assert.Equal("Not enough disk space: about 25 GB free is needed.", error.Message);
        Assert.Equal(RuntimePhase.Failed, Status("tracking").Phase);
        Assert.Empty(_bundles.Fetches);
    }

    [Fact]
    public async Task A_newer_version_of_a_runtime_that_was_here_is_queued_and_fetched_as_an_update_without_being_asked()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb, present: true);
        _bundles.Presence[("tracking", "1.1.0")] = FakeBundles.Of("tracking", "1.1.0", "base", 3 * Gb, 150 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        Assert.Equal(RuntimePhase.Ready, Status("tracking").Phase);
        var (release, started) = HoldFetch("tracking", 20 * Mb);

        await ExpectAsync(("tracking", "1.1.0"));
        await started.Task;

        var updating = Status("tracking");
        Assert.Equal((RuntimePhase.Updating, "1.1.0"), (updating.Phase, updating.Version));
        release.SetResult();
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
        Assert.Equal([("tracking", "1.1.0")], _bundles.Fetches);
    }

    [Fact]
    public async Task A_runtime_that_was_never_downloaded_is_never_started_without_the_person_even_when_a_newer_version_is_named()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("tracking", "1.1.0")] = FakeBundles.Of("tracking", "1.1.0", "base", 3 * Gb, 150 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        await ExpectAsync(("tracking", "1.1.0"));

        Assert.Equal((RuntimePhase.Missing, "1.1.0"), (Status("tracking").Phase, Status("tracking").Version));
        Assert.Empty(_bundles.Fetches);
    }

    [Fact]
    public async Task An_update_that_does_not_fit_on_the_disk_is_not_started_and_says_why_but_does_not_loop()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb, present: true);
        _bundles.Presence[("tracking", "1.1.0")] = FakeBundles.Of("tracking", "1.1.0", "base", 3 * Gb, 150 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        _free = 1 * Gb;

        await ExpectAsync(("tracking", "1.1.0"));

        var status = Status("tracking");
        Assert.Equal(RuntimePhase.Failed, status.Phase);
        Assert.StartsWith("Not enough disk space", status.Problem, StringComparison.Ordinal);
        Assert.Empty(_bundles.Fetches);
    }

    [Fact]
    public async Task A_newer_version_named_while_the_old_one_downloads_is_checked_after_the_download_ends()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.Presence[("tracking", "1.1.0")] = FakeBundles.Of("tracking", "1.1.0", "base", 3 * Gb, 150 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var (release, started) = HoldFetch("tracking", 20 * Mb);
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await started.Task;

        await ExpectAsync(("tracking", "1.1.0"));
        Assert.Equal("1.0.0", Status("tracking").Version); // the running download is not interrupted
        release.SetResult();

        // 1.0.0 became ready, so 1.1.0 is an update of a runtime that was here.
        await WaitUntilAsync(() => _bundles.Fetches.Contains(("tracking", "1.1.0")));
        Assert.Equal([("tracking", "1.0.0"), ("tracking", "1.1.0")], _bundles.Fetches);
    }

    [Fact]
    public async Task A_status_asked_for_often_looks_at_the_runtimes_again_at_most_every_five_minutes()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        Assert.Single(_bundles.PresenceCalls);

        _downloads.RefreshIfStale();
        _clock.Advance(TimeSpan.FromMinutes(4));
        _downloads.RefreshIfStale();
        await _downloads.WaitForChecksAsync();
        Assert.Single(_bundles.PresenceCalls);

        _clock.Advance(TimeSpan.FromMinutes(2));
        _downloads.RefreshIfStale();
        await _downloads.WaitForChecksAsync();
        Assert.Equal(2, _bundles.PresenceCalls.Count);
    }

    [Fact]
    public async Task The_same_versions_named_again_in_every_heartbeat_cost_no_check()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        await ExpectAsync(("tracking", "1.0.0"));
        await ExpectAsync(("tracking", "1.0.0"));

        Assert.Single(_bundles.PresenceCalls);
    }

    [Fact]
    public async Task A_check_that_cannot_reach_the_server_says_so_and_a_download_is_refused_in_words()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.PresenceError = new HttpRequestException("https://api.example.com/secret?sig=T0KEN is down");

        await ExpectAsync(("tracking", "1.0.0"));

        Assert.Equal("The runtime could not be looked at. Check the connection to the OccipLab server.", Status("tracking").Problem);
        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => _downloads.DownloadAsync("tracking", CancellationToken.None));
        Assert.StartsWith("The OccipLab server could not be reached", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_log.All, line => line.Contains("T0KEN", StringComparison.Ordinal));

        _bundles.PresenceError = null;
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status("tracking").Phase == RuntimePhase.Ready);
        Assert.Null(Status("tracking").Problem);
    }

    [Fact]
    public async Task A_runtime_that_fails_its_safety_check_when_looked_at_is_not_offered_as_ready()
    {
        _bundles.PresenceError = new BundleInvalidException("the manifest signature is wrong");

        await ExpectAsync(("tracking", "1.0.0"));

        var status = Status("tracking");
        Assert.NotEqual(RuntimePhase.Ready, status.Phase);
        Assert.Equal("The runtime did not pass its safety check. It was not used.", status.Problem);
    }

    [Fact]
    public async Task A_newer_version_after_a_restart_is_an_update_of_a_runtime_that_was_here()
    {
        var file = Path.Combine(Path.GetTempPath(), "fc-ready-" + Guid.NewGuid().ToString("N"), "ready-runtimes.json");
        try
        {
            _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb, present: true);
            _bundles.Presence[("tracking", "1.1.0")] = FakeBundles.Of("tracking", "1.1.0", "base", 3 * Gb, 150 * Mb, 10 * Mb);
            using (var first = new RuntimeDownloads(_bundles, _clock, "layers", _ => _free, ["tracking"], _log, file))
            {
                first.Expect(new Dictionary<string, string> { ["tracking"] = "1.0.0" });
                await first.WaitForChecksAsync();
                Assert.Equal(RuntimePhase.Ready, first.GetStatuses().Single().Phase);
            }

            Assert.DoesNotContain("layers", await File.ReadAllTextAsync(file), StringComparison.Ordinal); // role and version only

            using var second = new RuntimeDownloads(_bundles, _clock, "layers", _ => _free, ["tracking"], _log, file);
            second.Expect(new Dictionary<string, string> { ["tracking"] = "1.1.0" });
            await second.WaitForChecksAsync();
            await WaitUntilAsync(() => second.GetStatuses().Single().Phase == RuntimePhase.Ready);

            Assert.Equal([("tracking", "1.1.0")], _bundles.Fetches);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public async Task A_role_never_ready_before_is_not_updated_after_a_restart_and_a_damaged_file_is_ignored()
    {
        var folder = Path.Combine(Path.GetTempPath(), "fc-ready-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "ready-runtimes.json");
        await File.WriteAllTextAsync(file, "{ not json");
        try
        {
            _bundles.Presence[("tracking", "1.1.0")] = FakeBundles.Of("tracking", "1.1.0", "base", 3 * Gb, 150 * Mb, 10 * Mb);
            using var downloads = new RuntimeDownloads(_bundles, _clock, "layers", _ => _free, ["tracking"], _log, file);
            downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.1.0" });
            await downloads.WaitForChecksAsync();

            Assert.Equal(RuntimePhase.Missing, downloads.GetStatuses().Single().Phase);
            Assert.Empty(_bundles.Fetches);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Heartbeats_naming_the_same_versions_do_not_keep_the_runtimes_from_being_looked_at_again()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var expected = new Dictionary<string, string> { ["tracking"] = "1.0.0" };
        for (var minute = 0; minute < 6; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            _downloads.Expect(expected); // a heartbeat every minute
            _downloads.RefreshIfStale();
        }

        await _downloads.WaitForChecksAsync();

        Assert.Equal(2, _bundles.PresenceCalls.Count);
    }

    [Fact]
    public async Task A_runtime_that_could_not_be_checked_is_checked_again_by_the_next_heartbeat()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        _bundles.PresenceError = new HttpRequestException("down");
        await ExpectAsync(("tracking", "1.0.0"));
        Assert.NotNull(Status("tracking").Problem);

        _bundles.PresenceError = null;
        await ExpectAsync(("tracking", "1.0.0"));

        Assert.Null(Status("tracking").Problem);
        Assert.Equal(3 * Gb + 110 * Mb, Status("tracking").MissingBytes);
    }

    [Fact]
    public async Task A_job_that_joins_while_stop_is_under_way_is_stopped_too()
    {
        _bundles.Presence[("tracking", "1.0.0")] = FakeBundles.Of("tracking", "1.0.0", "base", 3 * Gb, 100 * Mb, 10 * Mb);
        await ExpectAsync(("tracking", "1.0.0"));
        var (_, started) = HoldFetch("tracking", 10 * Mb);
        using var firstToken = new CancellationTokenSource();
        using var lateToken = new CancellationTokenSource();
        Task? late = null;
        _downloads.StopRun = attemptId =>
        {
            _stopped.Add(attemptId);
            if (attemptId == "01JFIRST")
            {
                // While the first run is being stopped, another job asks for the same runtime.
                late = _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JLATE", "tracking.run", lateToken.Token);
                firstToken.Cancel();
            }
            else
            {
                lateToken.Cancel();
            }

            return true;
        };
        var first = _downloads.EnsureForRunAsync("tracking", "1.0.0", "01JFIRST", "tracking.run", firstToken.Token);
        await started.Task;

        await _downloads.StopAsync("tracking", CancellationToken.None);

        Assert.Equal(["01JFIRST", "01JLATE"], _stopped);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late!);
    }
}
