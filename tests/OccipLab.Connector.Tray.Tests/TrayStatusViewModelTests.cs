using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// The tray's view of the service (04 section 2a): every state maps to an icon, a tooltip and a menu, and the state is always
/// told in words, never by colour alone.
/// </summary>
public sealed class TrayStatusViewModelTests
{
    private static StatusDto Status(
        ConnectorState state,
        CurrentRunStatus? run = null,
        PreparingStatus? preparing = null,
        DateTimeOffset? pausedUntil = null,
        string? attention = null,
        IReadOnlyList<GpuStatus>? gpus = null) => new(
        state, "Desk PC", "Desk PC", true, state == ConnectorState.Paused, pausedUntil,
        gpus ?? [new GpuStatus("GeForce RTX 3090", 24576, 21504)], run, preparing, attention, "0.1.0");

    [Fact]
    public void Open_occiplab_is_offered_only_when_the_service_knows_the_web_address()
    {
        var without = new TrayStatusViewModel(Status(ConnectorState.Idle));
        var with = new TrayStatusViewModel(Status(ConnectorState.Idle) with { WebUrl = "https://app.example.com/" });

        Assert.False(without.Menu.CanOpenOccipLab);
        Assert.True(with.Menu.CanOpenOccipLab);
    }

    [Fact]
    public void Not_paired_says_so_and_offers_to_pair()
    {
        var view = new TrayStatusViewModel(Status(ConnectorState.NotPaired));

        Assert.Equal("Not paired", view.StateLabel);
        Assert.Equal(TrayIcon.NotPaired, view.Icon);
        Assert.Contains("Not paired", view.Tooltip);
        Assert.True(view.Menu.CanPair);
        Assert.False(view.Menu.CanPause);
        Assert.False(view.Menu.CanResume);
        Assert.False(view.Menu.CanStopCurrentRun);
        Assert.False(view.NeedsAttention);
    }

    [Fact]
    public void Idle_says_ready_and_names_the_free_gpu()
    {
        var view = new TrayStatusViewModel(Status(ConnectorState.Idle));

        Assert.Equal("Idle", view.StateLabel);
        Assert.Equal(TrayIcon.Idle, view.Icon);
        Assert.Contains("Ready for work", view.StateDetail);
        Assert.Contains("GeForce RTX 3090", view.StateDetail);
        Assert.Contains("21 GB free", view.StateDetail);
        Assert.True(view.Menu.CanPause);
        Assert.False(view.Menu.CanResume);
        Assert.False(view.Menu.CanStopCurrentRun);
        Assert.Null(view.ProgressPercent);
    }

    [Fact]
    public void Busy_names_the_job_and_the_percent_and_offers_to_stop()
    {
        var view = new TrayStatusViewModel(Status(ConnectorState.Busy, run: new CurrentRunStatus("Hive entrance, morning", "tracking.run", 41)));

        Assert.Equal("Busy", view.StateLabel);
        Assert.Equal(TrayIcon.Busy, view.Icon);
        Assert.Contains("Hive entrance, morning", view.StateDetail);
        Assert.Contains("41%", view.StateDetail);
        Assert.Equal(41, view.ProgressPercent);
        Assert.True(view.Menu.CanStopCurrentRun);
        Assert.True(view.Menu.CanPause);
        Assert.Contains("Busy", view.Tooltip);
    }

    [Fact]
    public void Preparing_says_the_download_in_words_with_its_progress()
    {
        var view = new TrayStatusViewModel(Status(ConnectorState.Preparing, preparing: new PreparingStatus("tracking", "1.0.0", 2150, 3072)));

        Assert.Equal("Preparing", view.StateLabel);
        Assert.Equal(TrayIcon.Preparing, view.Icon);
        Assert.Contains("2.1 of 3 GB", view.StateDetail);
        Assert.NotNull(view.ProgressPercent);
        Assert.InRange(view.ProgressPercent!.Value, 69, 71);
        Assert.True(view.Menu.CanStopCurrentRun);
    }

    [Fact]
    public void Paused_says_until_when_there_is_one()
    {
        var until = new DateTimeOffset(2026, 11, 27, 11, 43, 0, TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow));
        var view = new TrayStatusViewModel(Status(ConnectorState.Paused, pausedUntil: until));

        Assert.Equal("Paused", view.StateLabel);
        Assert.Equal(TrayIcon.Paused, view.Icon);
        Assert.Contains("11:43", view.StateDetail);
        Assert.True(view.Menu.CanResume);
        Assert.False(view.Menu.CanPause);
    }

    [Fact]
    public void Paused_without_a_time_says_until_resumed()
    {
        var view = new TrayStatusViewModel(Status(ConnectorState.Paused, pausedUntil: null));

        Assert.Contains("until you resume", view.StateDetail);
    }

    [Fact]
    public void Needs_attention_carries_the_reason_and_flashes()
    {
        var view = new TrayStatusViewModel(Status(ConnectorState.NeedsAttention, attention: "Update required: version 0.1.0 is no longer supported"));

        Assert.Equal("Needs attention", view.StateLabel);
        Assert.Equal(TrayIcon.NeedsAttention, view.Icon);
        Assert.Contains("Update required", view.StateDetail);
        Assert.Contains("Needs attention", view.Tooltip);
        Assert.True(view.NeedsAttention);
    }

    [Fact]
    public void Needs_attention_without_a_reason_still_says_run_checks()
    {
        var view = new TrayStatusViewModel(Status(ConnectorState.NeedsAttention, attention: null));

        Assert.Contains("Run checks", view.StateDetail);
        Assert.True(view.NeedsAttention);
    }

    [Fact]
    public void The_service_not_running_view_says_so_and_offers_only_to_quit()
    {
        var view = TrayStatusViewModel.ServiceNotRunning();

        Assert.Equal("Service not running", view.StateLabel);
        Assert.Equal(TrayIcon.ServiceNotRunning, view.Icon);
        Assert.Contains("occiplab-connector run", view.StateDetail);
        Assert.False(view.Menu.CanPause);
        Assert.False(view.Menu.CanPair);
        Assert.False(view.Menu.CanShowLogs);
        Assert.True(view.Menu.CanQuit);
        Assert.False(view.NeedsAttention);
    }

    [Fact]
    public void The_tooltip_always_carries_the_state_in_words()
    {
        foreach (var state in new[] { ConnectorState.NotPaired, ConnectorState.Idle, ConnectorState.Busy, ConnectorState.Preparing, ConnectorState.Paused, ConnectorState.NeedsAttention })
        {
            var view = new TrayStatusViewModel(Status(state));
            Assert.StartsWith(TrayStatusViewModel.AppTitle, view.Tooltip);
            Assert.Contains(view.StateLabel, view.Tooltip);
        }
    }

    [Fact]
    public void The_window_can_always_be_opened()
    {
        foreach (var state in new[] { ConnectorState.NotPaired, ConnectorState.Idle, ConnectorState.Busy, ConnectorState.Preparing, ConnectorState.Paused, ConnectorState.NeedsAttention })
        {
            Assert.True(new TrayStatusViewModel(Status(state)).Menu.CanOpenWindow);
        }

        Assert.True(TrayStatusViewModel.ServiceNotRunning().Menu.CanOpenWindow);
    }

    [Fact]
    public void The_downloads_label_counts_the_runtimes_being_fetched_and_is_absent_when_none_are()
    {
        var none = new TrayStatusViewModel(Status(ConnectorState.Idle));
        var ready = new RuntimeStatus("tracking", "1.4.0", RuntimePhase.Ready, 0, 0, 0, 0, null, null);
        var downloading = new RuntimeStatus("training", "1.2.0", RuntimePhase.Downloading, 100, 500, 400, 10, null, null);
        var one = new TrayStatusViewModel(Status(ConnectorState.Idle) with { Runtimes = [ready, downloading] });
        var two = new TrayStatusViewModel(Status(ConnectorState.Idle) with { Runtimes = [downloading, downloading with { Role = "tracking", Phase = RuntimePhase.Paused }] });

        Assert.Null(none.Menu.DownloadsLabel);
        Assert.Equal("1 active", one.Menu.DownloadsLabel);
        Assert.Equal("2 active", two.Menu.DownloadsLabel);
    }
}
