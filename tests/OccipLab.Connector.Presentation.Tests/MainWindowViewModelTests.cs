using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;

namespace OccipLab.Connector.Presentation.Tests;

/// <summary>The main window's view of the service: one test per state of the mock, in the mock's exact words.</summary>
public sealed class MainWindowViewModelTests
{
    private const long Gb = 1073741824;

    private static StatusDto Status(
        ConnectorState state,
        IReadOnlyList<GpuStatus>? gpus = null,
        IReadOnlyList<RunStatus>? runs = null,
        IReadOnlyList<RuntimeStatus>? runtimes = null,
        DateTimeOffset? pausedUntil = null,
        string? attention = null) => new(
        state, "Desk PC", "Desk PC", true, state == ConnectorState.Paused, pausedUntil,
        gpus ?? [Gpu("NVIDIA GeForce RTX 3090", 24576, 21812), Gpu("NVIDIA GeForce RTX 3060", 12288, 11469)],
        null, null, attention, "0.4.0", Runs: runs, Runtimes: runtimes);

    private static GpuStatus Gpu(string name, int vramMb, int freeVramMb, string? driver = "581.15", bool enabled = true, string? inUseBy = null) =>
        new(name, vramMb, freeVramMb, driver, Uuid: null, enabled, inUseBy);

    private static RunStatus Run(
        string attemptId,
        string kind,
        string? jobName,
        double? percent,
        string? stage,
        int? currentFrame = null,
        int? totalFrames = null,
        RunPhase phase = RunPhase.Running,
        string startedAt = "14:02") => new(
        attemptId, kind, jobName, percent, stage, currentFrame, totalFrames, phase,
        new DateTimeOffset(2026, 11, 29, int.Parse(startedAt[..2]), int.Parse(startedAt[3..]), 0, TimeSpan.Zero));

    private static RuntimeStatus Runtime(
        string role,
        string version,
        RuntimePhase phase,
        long doneBytes = 0,
        long totalBytes = 0,
        long missingBytes = 0,
        string? waitingJobKind = null,
        string? problem = null,
        long bytesPerSecond = 0) => new(role, version, phase, doneBytes, totalBytes, missingBytes, bytesPerSecond, waitingJobKind, problem);

    private static string At(DateTimeOffset local) =>
        TimeZoneInfo.ConvertTime(local, TimeZoneInfo.Local).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Not_paired_shows_the_hero_mode_and_says_not_paired_in_the_header()
    {
        var view = new MainWindowViewModel(Status(ConnectorState.NotPaired));

        Assert.Equal(MainWindowMode.NotPaired, view.Mode);
        Assert.Equal("Desk PC", view.Header.MachineName);
        Assert.Equal("Not paired", view.Header.StateWord);
        Assert.Equal("unpaired", view.Header.IconKey);
        Assert.Equal("Not paired with OccipLab · connector 0.4.0", view.Header.Account);
        Assert.False(view.CanPause);
        Assert.False(view.CanResume);
        Assert.True(view.DownloadsEnabled);
    }

    [Fact]
    public void Idle_shows_both_gpus_available_and_both_runtimes_ready_with_no_notice()
    {
        var view = new MainWindowViewModel(Status(
            ConnectorState.Idle,
            runtimes: [
                Runtime("tracking", "1.4.0", RuntimePhase.Ready),
                Runtime("training", "1.2.0", RuntimePhase.Ready),
            ]));

        Assert.Equal(MainWindowMode.Cards, view.Mode);
        Assert.Equal("Idle", view.Header.StateWord);
        Assert.Equal("idle", view.Header.IconKey);
        Assert.Equal("Paired with OccipLab · connector 0.4.0", view.Header.Account);
        Assert.True(view.CanPause);
        Assert.False(view.CanResume);
        Assert.Null(view.Notice);
        Assert.Equal(0, view.DownloadsBadge);

        Assert.Equal(2, view.Gpus.Count);
        foreach (var gpu in view.Gpus)
        {
            Assert.Equal("Available", gpu.StatusWord);
            Assert.Equal("ok", gpu.StatusKey);
            Assert.True(gpu.IsOn);
            Assert.Null(gpu.Note);
        }

        Assert.Equal(2, view.Runtimes.Count);
        foreach (var runtime in view.Runtimes)
        {
            Assert.Equal("Ready (downloaded and verified)", runtime.StatusText);
            Assert.Equal("ready", runtime.StatusKey);
            Assert.Null(runtime.Percent);
            Assert.False(runtime.CanDownload);
        }

        Assert.Empty(view.Jobs);
        Assert.Equal("No jobs are running here. Jobs you start in the web app on this computer appear here.", view.JobsEmptyText);
    }

    [Fact]
    public void A_downloading_runtime_shows_its_speed_and_time_left()
    {
        var gb = 1024L * 1024 * 1024;
        var view = new MainWindowViewModel(Status(
            ConnectorState.Busy,
            runtimes: [Runtime("training", "1.2.0", RuntimePhase.Downloading, gb, 3 * gb, bytesPerSecond: 20L * 1024 * 1024)]));

        Assert.Equal("Downloading · 1.0 of 3.0 GB · 33% · 20.0 MB/s · about 2 min left", view.Runtimes[0].StatusText);
    }

    [Fact]
    public void A_queued_runtime_says_waiting_and_a_checked_one_says_so()
    {
        var gb = 1024L * 1024 * 1024;
        var view = new MainWindowViewModel(Status(
            ConnectorState.Busy,
            runtimes: [
                Runtime("tracking", "1.4.0", RuntimePhase.Queued, 0, 3 * gb),
                Runtime("training", "1.2.0", RuntimePhase.Verifying, 3 * gb, 3 * gb),
            ]));

        Assert.StartsWith("Waiting · ", view.Runtimes[0].StatusText, StringComparison.Ordinal);
        Assert.StartsWith("Checking the download...", view.Runtimes[1].StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void Busy_shows_the_running_and_preparing_jobs_the_gpus_and_the_download_in_the_mock_s_words()
    {
        var view = new MainWindowViewModel(Status(
            ConnectorState.Busy,
            gpus: [
                Gpu("NVIDIA GeForce RTX 3090", 24576, 10035, inUseBy: "tracking"),
                Gpu("NVIDIA GeForce RTX 3060", 12288, 11469, enabled: false),
            ],
            runs: [
                Run("a-1", "tracking", "Hive entrance, morning", 41, "tracking frames", 412, 1000, startedAt: "14:02"),
                Run("a-2", "training", "Feeder camera B", null, null, phase: RunPhase.Preparing, startedAt: "14:05"),
            ],
            runtimes: [
                Runtime("tracking", "1.4.0", RuntimePhase.Ready),
                Runtime("training", "1.2.0", RuntimePhase.Downloading, 202958643, (long)(0.5 * Gb), waitingJobKind: "training"),
            ]));

        Assert.Equal("Busy", view.Header.StateWord);
        Assert.Equal("busy", view.Header.IconKey);
        Assert.Null(view.Notice);
        Assert.Equal(1, view.DownloadsBadge);

        var gpu1 = view.Gpus[0];
        Assert.Equal("24 GB · 9.8 GB free · driver 581.15", gpu1.Detail);
        Assert.Equal("In use by Tracking", gpu1.StatusWord);
        Assert.Equal("use", gpu1.StatusKey);
        Assert.True(gpu1.IsOn);

        var gpu2 = view.Gpus[1];
        Assert.Equal("Turned off", gpu2.StatusWord);
        Assert.Equal("off", gpu2.StatusKey);
        Assert.False(gpu2.IsOn);
        Assert.Equal("OccipLab will not send jobs to this GPU.", gpu2.Note);

        var running = view.Jobs[0];
        Assert.Equal("Tracking", running.KindWord);
        Assert.Equal("Hive entrance, morning", running.Name);
        Assert.Equal("Tracking frames 412 of 1,000", running.Stage);
        Assert.Equal(41, running.Percent);
        Assert.Equal($"started {At(new DateTimeOffset(2026, 11, 29, 14, 2, 0, TimeSpan.Zero))}", running.Started);
        Assert.False(running.IsPreparing);
        Assert.False(running.IsStopping);
        Assert.True(running.CanStop);
        Assert.False(running.CanForceStop);

        var preparing = view.Jobs[1];
        Assert.Equal("Training", preparing.KindWord);
        Assert.Equal("Feeder camera B", preparing.Name);
        Assert.Equal("Waiting for the training runtime download · 38%", preparing.Stage);
        Assert.Equal(202958643 * 100.0 / 536870912, preparing.Percent);
        Assert.True(preparing.IsPreparing);
        Assert.True(preparing.CanStop);
        Assert.False(preparing.CanForceStop);

        var runtime = view.Runtimes[1];
        Assert.Equal("Training runtime 1.2.0", runtime.Name);
        Assert.Equal("Downloading · 0.2 of 0.5 GB · 38% · Measuring speed...", runtime.StatusText);
        Assert.Equal("downloading", runtime.StatusKey);
        Assert.Equal(202958643 * 100.0 / 536870912, runtime.Percent);
        Assert.False(runtime.CanDownload);
    }

    [Fact]
    public void Missing_layers_offer_the_one_time_download_for_both_roles_and_for_one()
    {
        var both = new MainWindowViewModel(Status(
            ConnectorState.Idle,
            runtimes: [
                Runtime("tracking", "1.4.0", RuntimePhase.Missing, missingBytes: (long)(3.1 * Gb)),
                Runtime("training", "1.2.0", RuntimePhase.Missing, missingBytes: 536870912),
            ]));

        Assert.NotNull(both.Notice);
        Assert.Equal(NoticeKind.Info, both.Notice!.Kind);
        Assert.Equal(
            "Tracking and training need a one-time download before their first job (3.6 GB). Download now so jobs start without waiting.",
            both.Notice.Text);
        Assert.Equal("download-runtimes", both.Notice.PrimaryAction);
        Assert.Equal("Not downloaded · 3.1 GB", both.Runtimes[0].StatusText);
        Assert.Equal("Not downloaded · 0.5 GB", both.Runtimes[1].StatusText);
        Assert.Equal("missing", both.Runtimes[0].StatusKey);
        Assert.True(both.Runtimes[0].CanDownload);
        Assert.True(both.Runtimes[1].CanDownload);

        var one = new MainWindowViewModel(Status(
            ConnectorState.Idle,
            runtimes: [Runtime("training", "1.2.0", RuntimePhase.Missing, missingBytes: 536870912)]));

        Assert.Equal(
            "Training needs a one-time download before its first job (0.5 GB).",
            one.Notice!.Text);
        Assert.Equal("download-runtimes", one.Notice.PrimaryAction);
    }

    [Fact]
    public void Stopping_shows_the_grace_line_and_only_the_force_stop()
    {
        var view = new MainWindowViewModel(Status(
            ConnectorState.Busy,
            runs: [
                Run("a-1", "tracking", "Hive entrance, morning", 41, "tracking frames", 412, 1000, startedAt: "14:02"),
                Run("a-2", "reanchor", "Feeder camera B", 72, null, phase: RunPhase.Stopping, startedAt: "13:48"),
            ]));

        var stopping = view.Jobs[1];
        Assert.Equal("Re-anchoring", stopping.KindWord);
        Assert.True(stopping.IsStopping);
        Assert.Equal("Stopping... the job has up to 60 s to save its work", stopping.Stage);
        Assert.Equal(72, stopping.Percent);
        Assert.True(stopping.CanForceStop);
        Assert.False(stopping.CanStop);
    }

    [Fact]
    public void Paused_says_until_when_and_offers_to_resume_only()
    {
        var until = new DateTimeOffset(2026, 11, 29, 15, 30, 0, TimeSpan.Zero);
        var view = new MainWindowViewModel(Status(ConnectorState.Paused, pausedUntil: until));

        Assert.Equal("Paused", view.Header.StateWord);
        Assert.Equal("paused", view.Header.IconKey);
        Assert.True(view.CanResume);
        Assert.False(view.CanPause);

        Assert.NotNull(view.Notice);
        Assert.Equal(NoticeKind.Info, view.Notice!.Kind);
        Assert.Equal($"No new work until {At(until)}. Jobs that are already running keep going.", view.Notice.Text);
        Assert.Null(view.Notice.PrimaryAction);
    }

    [Fact]
    public void Needs_attention_shows_the_reason_as_a_warning_and_no_pause()
    {
        var view = new MainWindowViewModel(Status(
            ConnectorState.NeedsAttention,
            attention: "This connector is too old for the server. Update the connector to take work again."));

        Assert.Equal("Needs attention", view.Header.StateWord);
        Assert.Equal("attention", view.Header.IconKey);
        Assert.False(view.CanPause);
        Assert.False(view.CanResume);

        Assert.NotNull(view.Notice);
        Assert.Equal(NoticeKind.Warning, view.Notice!.Kind);
        Assert.Equal("This connector is too old for the server. Update the connector to take work again.", view.Notice.Text);
        Assert.Null(view.Notice.PrimaryAction);
    }

    [Fact]
    public void The_service_not_running_view_says_so_and_offers_to_start_it()
    {
        var view = MainWindowViewModel.ServiceNotRunning("Desk PC");

        Assert.Equal(MainWindowMode.ServiceNotRunning, view.Mode);
        Assert.Equal("Desk PC", view.Header.MachineName);
        Assert.Equal("Service not running", view.Header.StateWord);
        Assert.Equal("down", view.Header.IconKey);
        Assert.Equal("OccipLab Connector", view.Header.Account);
        Assert.False(view.CanPause);
        Assert.False(view.CanResume);
        Assert.False(view.DownloadsEnabled);
        Assert.Empty(view.Gpus);
        Assert.Empty(view.Jobs);
        Assert.Empty(view.Runtimes);
        Assert.Equal(0, view.DownloadsBadge);

        Assert.NotNull(view.Notice);
        Assert.Equal(NoticeKind.Error, view.Notice!.Kind);
        Assert.Equal("The connector service is not running. Jobs cannot run until it starts.", view.Notice.Text);
        Assert.Equal("start-service", view.Notice.PrimaryAction);
    }

    [Fact]
    public void A_gpu_below_one_free_gigabyte_is_busy_with_other_apps_and_a_second_one_can_be_off()
    {
        var view = new MainWindowViewModel(Status(
            ConnectorState.Idle,
            gpus: [
                Gpu("NVIDIA GeForce RTX 3090", 24576, 800),
                Gpu("NVIDIA GeForce RTX 3060", 12288, 11469, enabled: false),
            ]));

        var busy = view.Gpus[0];
        Assert.Equal("Busy with other apps", busy.StatusWord);
        Assert.Equal("apps", busy.StatusKey);
        Assert.True(busy.IsOn);
        Assert.Equal("Free memory is below the minimum for a job. It is available again when other apps let go of it.", busy.Note);

        var off = view.Gpus[1];
        Assert.Equal("Turned off", off.StatusWord);
        Assert.False(off.IsOn);
    }

    [Fact]
    public void With_every_gpu_off_the_window_warns_that_the_computer_takes_no_gpu_jobs()
    {
        var view = new MainWindowViewModel(Status(
            ConnectorState.Idle,
            gpus: [
                Gpu("NVIDIA GeForce RTX 3090", 24576, 21812, enabled: false),
                Gpu("NVIDIA GeForce RTX 3060", 12288, 11469, enabled: false),
            ]));

        Assert.True(view.AllGpusOff);
        Assert.Equal("No GPU is on: this computer takes no GPU jobs.", view.AllGpusOffText);
        foreach (var gpu in view.Gpus)
        {
            Assert.Equal("Turned off", gpu.StatusWord);
            Assert.False(gpu.IsOn);
        }
    }
}
