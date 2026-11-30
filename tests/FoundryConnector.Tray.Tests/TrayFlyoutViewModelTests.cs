using FoundryConnector.Ipc;
using FoundryConnector.Tray.Flyout;

namespace FoundryConnector.Tray.Tests;

/// <summary>The flyout's header and rows for each state, as the mocks <c>tray-flyout-*.png</c> show them.</summary>
public sealed class TrayFlyoutViewModelTests
{
    private static readonly GpuStatus[] TwoGpus =
    [
        new("GeForce RTX 3090", 24576, 10000, "581.15", "GPU-1"),
        new("GeForce RTX 3060", 12288, 11000, "581.15", "GPU-2"),
    ];

    private static StatusDto Status(ConnectorState state, DateTimeOffset? until = null, IReadOnlyList<GpuStatus>? gpus = null) => new(
        state, "Desk PC", state == ConnectorState.NotPaired ? null : "Desk PC", state != ConnectorState.NotPaired, state == ConnectorState.Paused, until,
        gpus ?? TwoGpus, null, null, null, "0.4.0", "https://app.example.test");

    private static TrayFlyoutViewModel Flyout(StatusDto status) => new(new TrayStatusViewModel(status));

    private static string[] Rows(TrayFlyoutViewModel view) =>
        view.Entries.Select(e => e.Item is null ? "---" : e.Item.Text + (e.Item.Right is null ? string.Empty : $" [{e.Item.Right}]")).ToArray();

    [Fact]
    public void Busy_shows_the_job_its_percent_a_bar_the_pause_submenu_and_the_download_count()
    {
        var status = Status(ConnectorState.Busy) with
        {
            Runs = [new RunStatus("a1", "tracking", "Hive entrance, morning", 41, "tracking", 410, 1000, RunPhase.Running, DateTimeOffset.Now)],
            Runtimes = [new RuntimeStatus("training", "1.2.0", RuntimePhase.Downloading, 200, 500, 300, 1000, null, null)],
        };

        var view = Flyout(status);

        Assert.Equal("Foundry Connector · Busy", view.Title);
        Assert.Equal("Tracking “Hive entrance, morning” · 41%", view.Detail);
        Assert.Equal(41, view.ProgressPercent);
        Assert.False(view.StripedProgress);
        Assert.Equal(FlyoutDot.Accent, view.Dot);
        Assert.Equal(
            [
                "Open Foundry Connector", "Pause new work", "Stop the current run…", "---",
                "Downloads [1 active]", "Open Foundry", "Show logs", "Run checks", "---", "Quit tray (the connector keeps running)",
            ],
            Rows(view));
        Assert.True(view.Entries[1].Item!.HasSubmenu);
        Assert.True(view.Entries[0].Item!.Emphasis);
    }

    [Fact]
    public void Busy_from_the_old_current_run_field_still_reads_the_same()
    {
        var status = Status(ConnectorState.Busy) with { CurrentRun = new CurrentRunStatus("Hive entrance, morning", "tracking", 41) };

        var view = Flyout(status);

        Assert.Equal("Tracking “Hive entrance, morning” · 41%", view.Detail);
        Assert.Equal(41, view.ProgressPercent);
    }

    [Fact]
    public void Several_runs_are_counted_and_a_run_without_a_name_or_percent_says_only_the_kind()
    {
        var run = new RunStatus("a1", "training", null, null, null, null, null, RunPhase.Running, DateTimeOffset.Now);

        Assert.Equal("Training", Flyout(Status(ConnectorState.Busy) with { Runs = [run] }).Detail);
        Assert.Equal("2 jobs running", Flyout(Status(ConnectorState.Busy) with { Runs = [run, run with { AttemptId = "a2" }] }).Detail);
        Assert.Null(Flyout(Status(ConnectorState.Busy) with { Runs = [run] }).ProgressPercent);
    }

    [Fact]
    public void Idle_counts_the_gpus_that_are_on()
    {
        var view = Flyout(Status(ConnectorState.Idle));

        Assert.Equal("Foundry Connector · Idle", view.Title);
        Assert.Equal("Waiting for work · 2 GPUs on", view.Detail);
        Assert.Equal(FlyoutDot.Success, view.Dot);
        Assert.Null(view.ProgressPercent);
        Assert.Equal(
            ["Open Foundry Connector", "Pause new work", "---", "Downloads", "Open Foundry", "Show logs", "Run checks", "---", "Quit tray (the connector keeps running)"],
            Rows(view));
    }

    [Fact]
    public void Idle_with_one_gpu_off_or_all_off_or_none_says_so()
    {
        var oneOff = new GpuStatus[] { TwoGpus[0], TwoGpus[1] with { Enabled = false } };
        var allOff = TwoGpus.Select(g => g with { Enabled = false }).ToArray();

        Assert.Equal("Waiting for work · 1 GPU on", Flyout(Status(ConnectorState.Idle, gpus: oneOff)).Detail);
        Assert.Equal("Waiting for work · every GPU is off", Flyout(Status(ConnectorState.Idle, gpus: allOff)).Detail);
        Assert.Equal("Waiting for work", Flyout(Status(ConnectorState.Idle, gpus: [])).Detail);
    }

    [Fact]
    public void Paused_offers_resume_instead_of_pause_and_says_until_when()
    {
        var until = new DateTimeOffset(2026, 11, 29, 15, 30, 0, TimeSpan.Zero);

        var view = Flyout(Status(ConnectorState.Paused, until));

        Assert.Equal("Foundry Connector · Paused", view.Title);
        Assert.Equal($"No new work until {until.ToLocalTime():HH:mm}", view.Detail);
        Assert.Equal(FlyoutDot.Muted, view.Dot);
        Assert.Equal(
            ["Open Foundry Connector", "Resume", "---", "Downloads", "Open Foundry", "Show logs", "Run checks", "---", "Quit tray (the connector keeps running)"],
            Rows(view));
        Assert.Equal("No new work until you resume", Flyout(Status(ConnectorState.Paused)).Detail);
    }

    [Fact]
    public void Not_paired_leads_with_pairing_and_hides_what_needs_a_pairing()
    {
        var view = Flyout(Status(ConnectorState.NotPaired));

        Assert.Equal("Foundry Connector · Not paired", view.Title);
        Assert.Equal("Pair this computer to run jobs", view.Detail);
        Assert.Equal(
            ["Pair this computer", "Open Foundry Connector", "---", "Show logs", "Run checks", "---", "Quit tray (the connector keeps running)"],
            Rows(view));
        Assert.Equal(FlyoutAction.Pair, view.Entries[0].Item!.Action);
        Assert.True(view.Entries[0].Item!.Emphasis);
    }

    [Fact]
    public void Service_down_offers_only_the_window_and_quit_and_the_title_is_just_the_name()
    {
        var view = new TrayFlyoutViewModel(TrayStatusViewModel.ServiceNotRunning());

        Assert.Equal("Foundry Connector", view.Title);
        Assert.Equal("Jobs cannot run until it starts.", view.Detail);
        Assert.Equal(FlyoutDot.Danger, view.Dot);
        Assert.Equal(["Open Foundry Connector", "---", "Quit tray (the connector keeps running)"], Rows(view));
    }

    [Fact]
    public void Preparing_shows_a_striped_bar_and_needs_attention_shows_its_words()
    {
        var preparing = Status(ConnectorState.Preparing) with { Preparing = new PreparingStatus("tracking", "1.0.0", 1024, 3072) };
        var attention = Status(ConnectorState.NeedsAttention) with { Attention = "The NVIDIA driver is too old." };

        var p = Flyout(preparing);
        var a = Flyout(attention);

        Assert.True(p.StripedProgress);
        Assert.InRange(p.ProgressPercent!.Value, 33.3, 33.4);
        Assert.Equal(FlyoutDot.Accent, p.Dot);
        Assert.Equal("The NVIDIA driver is too old.", a.Detail);
        Assert.Equal(FlyoutDot.Warning, a.Dot);
    }

    [Fact]
    public void Open_foundry_is_left_out_when_the_service_has_no_web_address()
    {
        var view = Flyout(Status(ConnectorState.Idle) with { WebUrl = null });

        Assert.DoesNotContain("Open Foundry", Rows(view));
    }

    [Fact]
    public void Every_row_has_a_name_a_screen_reader_can_say()
    {
        var status = Status(ConnectorState.Busy) with
        {
            Runtimes = [new RuntimeStatus("training", "1.2.0", RuntimePhase.Downloading, 200, 500, 300, 1000, null, null)],
        };

        var items = Flyout(status).Entries.Where(e => e.Item is not null).Select(e => e.Item!).ToList();

        Assert.All(items, i => Assert.False(string.IsNullOrWhiteSpace(i.AccessibleName)));
        Assert.Contains(items, i => i.AccessibleName == "Downloads, 1 active");
        Assert.Contains(items, i => i.AccessibleName == "Pause new work");
    }

    [Fact]
    public void The_status_the_view_was_made_from_is_kept_and_a_stopped_service_has_none()
    {
        var status = Status(ConnectorState.Idle);

        Assert.Same(status, new TrayStatusViewModel(status).Status);
        Assert.Null(TrayStatusViewModel.ServiceNotRunning().Status);
    }
}
