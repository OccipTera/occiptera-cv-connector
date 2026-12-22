using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;

namespace OccipLab.Connector.Presentation.Tests;

/// <summary>The confirmations in the mocks' exact words, what the window remembers of finished downloads, and the hero's GPU line.</summary>
public sealed class WindowActionsTextTests
{
    private const long Gb = 1073741824;

    private static StatusDto Status(
        IReadOnlyList<GpuStatus>? gpus = null,
        IReadOnlyList<RunStatus>? runs = null,
        IReadOnlyList<RuntimeStatus>? runtimes = null,
        ConnectorState state = ConnectorState.Idle) => new(
        state, "Desk PC", "Desk PC", true, false, null,
        gpus ?? [new GpuStatus("NVIDIA GeForce RTX 3090", 24576, 21812, "581.15", "GPU-11111111-2222-3333-4444-555555555555")],
        null, null, null, "0.4.0", Runs: runs, Runtimes: runtimes);

    private static RuntimeStatus Runtime(string role, RuntimePhase phase, long done = 0, long total = 3 * Gb, string? waiting = null) =>
        new(role, "1.0.0", phase, done, total, total - done, 0, waiting, null);

    [Fact]
    public void Stop_a_job_names_the_job_in_quotes_and_says_the_web_app_offers_a_rerun()
    {
        var text = ConfirmTexts.StopJob("Tracking", "Hive entrance, morning");

        Assert.Equal("Stop this job?", text.Title);
        Assert.Equal(
            "Tracking “Hive entrance, morning” stops and is marked as stopped by you. The web app offers to run it again.",
            text.Message);
        Assert.Equal("Stop job", text.ConfirmButton);
        Assert.False(text.Danger);
    }

    [Fact]
    public void A_job_without_a_name_is_spoken_of_by_its_kind()
    {
        Assert.StartsWith("The tracking job stops", ConfirmTexts.StopJob("Tracking", null).Message, StringComparison.Ordinal);
        Assert.Contains("It is running The tracking job.", ConfirmTexts.TurnOffGpuInUse("Tracking", "").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Force_stop_and_detach_are_dangerous_actions()
    {
        var force = ConfirmTexts.ForceStop();
        Assert.Equal("Force stop now?", force.Title);
        Assert.Equal("The job is ended at once and may lose the work since its last save.", force.Message);
        Assert.True(force.Danger);

        var detach = ConfirmTexts.Detach();
        Assert.Equal("Detach this computer?", detach.Title);
        Assert.Equal(
            "OccipLab will no longer send jobs here and this computer’s credential is deleted. Windows will ask for an administrator.",
            detach.Message);
        Assert.Equal("Detach", detach.ConfirmButton);
        Assert.True(detach.Danger);
        Assert.Equal("shield", detach.ConfirmGlyph);
    }

    [Fact]
    public void Turning_off_a_gpu_in_use_says_the_job_keeps_running()
    {
        var text = ConfirmTexts.TurnOffGpuInUse("Tracking", "Hive entrance, morning");

        Assert.Equal("Turn off this GPU?", text.Title);
        Assert.Equal(
            "It is running Tracking “Hive entrance, morning”. The job keeps running; no new jobs will be sent to this GPU.",
            text.Message);
        Assert.Equal("Turn off", text.ConfirmButton);
    }

    [Fact]
    public void Stopping_a_download_a_job_waits_for_says_the_job_stops_too()
    {
        var text = ConfirmTexts.StopDownloadWithJob("training", "Feeder camera B");

        Assert.Equal("Stop this download?", text.Title);
        Assert.Equal("The training job “Feeder camera B” is waiting for it and will stop too.", text.Message);
        Assert.Equal("Stop download and job", text.ConfirmButton);
    }

    [Fact]
    public void A_gpu_in_use_knows_which_job_holds_it()
    {
        var run = new RunStatus("01JA", "tracking", "Hive entrance, morning", 41, "tracking", 412, 1000, RunPhase.Running, DateTimeOffset.UtcNow);
        var view = new MainWindowViewModel(Status(
            gpus: [new GpuStatus("NVIDIA GeForce RTX 3090", 24576, 10035, "581.15", "GPU-11111111-2222-3333-4444-555555555555", true, "tracking")],
            runs: [run]));

        var gpu = Assert.Single(view.Gpus);
        Assert.Equal("Tracking", gpu.InUseKind);
        Assert.Equal("Hive entrance, morning", gpu.InUseJobName);
    }

    [Fact]
    public void A_gpu_that_is_free_has_no_holder()
    {
        var gpu = Assert.Single(new MainWindowViewModel(Status()).Gpus);

        Assert.Null(gpu.InUseKind);
        Assert.Null(gpu.InUseJobName);
    }

    [Fact]
    public void The_hero_names_the_first_gpu_without_the_vendor_word()
    {
        var view = new MainWindowViewModel(Status(state: ConnectorState.NotPaired));

        Assert.Equal("Found GeForce RTX 3090 (24 GB), driver 581.15", view.HeroGpuLine);
    }

    [Fact]
    public void The_hero_has_no_line_without_a_gpu_and_counts_the_others()
    {
        Assert.Null(new MainWindowViewModel(Status(gpus: [], state: ConnectorState.NotPaired)).HeroGpuLine);
        Assert.Null(MainWindowViewModel.ServiceNotRunning("Desk PC").HeroGpuLine);

        var two = new MainWindowViewModel(Status(
            gpus: [new GpuStatus("NVIDIA A", 24576, 1, "581.15"), new GpuStatus("NVIDIA B", 12288, 1, "581.15")],
            state: ConnectorState.NotPaired));
        Assert.Equal("Found A (24 GB), driver 581.15 and 1 more", two.HeroGpuLine);
    }

    [Fact]
    public void A_download_a_job_waits_for_carries_the_job_s_kind_and_name_for_the_stop_question()
    {
        var run = new RunStatus("01JB", "training", "Feeder camera B", 38, null, null, null, RunPhase.Preparing, DateTimeOffset.UtcNow);
        var view = new DownloadsViewModel(Status(
            runs: [run],
            runtimes: [Runtime("training", RuntimePhase.Downloading, Gb, waiting: "training")]));

        var row = Assert.Single(view.Rows);
        Assert.True(row.StopNeedsConfirm);
        Assert.Equal("training", row.WaitingJobKind);
        Assert.Equal("Feeder camera B", row.WaitingJobName);
    }

    [Fact]
    public void A_download_nobody_waits_for_has_no_job_to_name()
    {
        var view = new DownloadsViewModel(Status(runtimes: [Runtime("training", RuntimePhase.Downloading, Gb)]));

        var row = Assert.Single(view.Rows);
        Assert.False(row.StopNeedsConfirm);
        Assert.Null(row.WaitingJobKind);
        Assert.Null(row.WaitingJobName);
    }

    [Fact]
    public void A_runtime_that_finishes_while_the_window_is_open_is_listed_as_finished_until_cleared()
    {
        var tracker = new DownloadsTracker();
        tracker.Observe(Status(runtimes: [Runtime("training", RuntimePhase.Downloading, Gb), Runtime("tracking", RuntimePhase.Ready, 3 * Gb)]));
        Assert.Empty(tracker.Finished);

        tracker.Observe(Status(runtimes: [Runtime("training", RuntimePhase.Ready, 3 * Gb), Runtime("tracking", RuntimePhase.Ready, 3 * Gb)]));
        Assert.Equal(["training"], tracker.Finished.Select(r => r.Role).ToArray());

        // Still ready on the next tick: listed once, not again.
        tracker.Observe(Status(runtimes: [Runtime("training", RuntimePhase.Ready, 3 * Gb)]));
        Assert.Single(tracker.Finished);

        tracker.Clear();
        Assert.Empty(tracker.Finished);
    }

    [Fact]
    public void A_runtime_that_was_stopped_is_not_a_finished_one()
    {
        var tracker = new DownloadsTracker();
        tracker.Observe(Status(runtimes: [Runtime("training", RuntimePhase.Paused, Gb)]));
        tracker.Observe(Status(runtimes: [Runtime("training", RuntimePhase.Missing, 0)]));
        tracker.Observe(Status(runtimes: [Runtime("training", RuntimePhase.Ready, 3 * Gb)]));

        Assert.Empty(tracker.Finished);
    }

    [Fact]
    public void A_status_without_runtimes_changes_nothing()
    {
        var tracker = new DownloadsTracker();
        tracker.Observe(Status(runtimes: null));

        Assert.Empty(tracker.Finished);
    }

    [Fact]
    public void The_downloads_view_lists_the_finished_ones_as_ready_rows()
    {
        var tracker = new DownloadsTracker();
        tracker.Observe(Status(runtimes: [Runtime("training", RuntimePhase.Downloading, Gb)]));
        var done = Status(runtimes: [Runtime("training", RuntimePhase.Ready, 3 * Gb)]);
        tracker.Observe(done);

        var view = new DownloadsViewModel(done, tracker.Finished);

        Assert.Empty(view.Rows);
        var row = Assert.Single(view.FinishedRows);
        Assert.Equal("Training runtime 1.0.0", row.Title);
        Assert.Equal("Ready", row.Detail);
        Assert.False(view.IsEmpty);
    }
}
