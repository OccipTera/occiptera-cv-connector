using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray;
using OccipLab.Connector.Tray.Flyout;
using OccipLab.Connector.Tray.Windows;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>What the main window does with the service, tested without a desktop: the refresh, "Later", and every action's refusal in words.</summary>
public sealed class MainWindowPresenterTests
{
    private const long Gb = 1073741824;
    private const string Uuid = "GPU-11111111-2222-3333-4444-555555555555";

    private static StatusDto Status(IReadOnlyList<RuntimeStatus>? runtimes = null, string machine = "Desk PC") => new(
        ConnectorState.Idle, machine, "Desk PC", true, false, null,
        [new GpuStatus("NVIDIA GeForce RTX 3090", 24576, 21812, "581.15", Uuid)],
        null, null, null, "0.4.0", WebUrl: "https://occiplab.example.com", Runtimes: runtimes);

    private static RuntimeStatus Runtime(string role, RuntimePhase phase) =>
        new(role, "1.0.0", phase, 0, 3 * Gb, 3 * Gb, 0, null, null);

    private static (MainWindowPresenter Presenter, FakePipeClient Client) Make(StatusDto? status = null)
    {
        var client = new FakePipeClient();
        if (status is not null)
        {
            client.Status = status;
        }

        return (new MainWindowPresenter(new TrayController(client)), client);
    }

    [Fact]
    public async Task Refresh_turns_the_status_into_the_window_s_view_and_keeps_it()
    {
        var (presenter, _) = Make(Status());

        var view = await presenter.RefreshAsync(CancellationToken.None);

        Assert.Equal(MainWindowMode.Cards, view.Mode);
        Assert.Equal("Idle", view.Header.StateWord);
        Assert.Equal("Desk PC", presenter.LastStatus!.MachineName);
        Assert.Equal("https://occiplab.example.com", presenter.WebUrl);
    }

    [Fact]
    public async Task A_service_that_is_not_there_is_the_service_down_view_with_the_last_machine_name()
    {
        var (presenter, client) = Make(Status(machine: "Lab PC"));
        await presenter.RefreshAsync(CancellationToken.None);

        client.FailWith = new ServiceNotRunningException();
        var view = await presenter.RefreshAsync(CancellationToken.None);

        Assert.Equal(MainWindowMode.ServiceNotRunning, view.Mode);
        Assert.Equal("Lab PC", view.Header.MachineName);
        Assert.Equal("Service not running", view.Header.StateWord);
        Assert.Null(presenter.LastStatus);
    }

    [Fact]
    public async Task Later_hides_the_download_notice_and_nothing_else()
    {
        var (presenter, _) = Make(Status([Runtime("tracking", RuntimePhase.Missing)]));
        var view = await presenter.RefreshAsync(CancellationToken.None);
        Assert.Equal("download-runtimes", presenter.VisibleNotice(view)!.PrimaryAction);

        presenter.DismissDownloadNotice();

        Assert.Null(presenter.VisibleNotice(view));
        var down = MainWindowViewModel.ServiceNotRunning("Desk PC");
        Assert.NotNull(presenter.VisibleNotice(down));
    }

    [Fact]
    public async Task Download_now_asks_for_every_missing_or_failed_runtime_and_no_other()
    {
        var (presenter, client) = Make(Status(
            [Runtime("tracking", RuntimePhase.Missing), Runtime("training", RuntimePhase.Failed), Runtime("reanchor", RuntimePhase.Ready)]));
        await presenter.RefreshAsync(CancellationToken.None);

        var problem = await presenter.DownloadAllAsync(CancellationToken.None);

        Assert.Null(problem);
        Assert.Equal(["runtimeDownload:tracking", "runtimeDownload:training"], client.Calls.Where(c => c.StartsWith("runtimeDownload", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Download_now_with_nothing_missing_sends_nothing()
    {
        var (presenter, client) = Make(Status([Runtime("tracking", RuntimePhase.Ready)]));
        await presenter.RefreshAsync(CancellationToken.None);

        Assert.Null(await presenter.DownloadAllAsync(CancellationToken.None));

        Assert.DoesNotContain(client.Calls, c => c.StartsWith("runtimeDownload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_gpu_switch_goes_to_the_service_by_uuid()
    {
        var (presenter, client) = Make();

        Assert.Null(await presenter.SetGpuAsync(Uuid, false, CancellationToken.None));
        Assert.Null(await presenter.SetGpuAsync(Uuid, true, CancellationToken.None));

        Assert.Equal([$"gpu:{Uuid}:off", $"gpu:{Uuid}:on"], client.Calls);
    }

    [Fact]
    public async Task Stop_and_force_stop_send_the_attempt_with_the_right_flag()
    {
        var (presenter, client) = Make();

        await presenter.StopJobAsync("01JA", force: false, CancellationToken.None);
        await presenter.StopJobAsync("01JA", force: true, CancellationToken.None);

        Assert.Equal(["stopRun:01JA:stop", "stopRun:01JA:force"], client.Calls);
    }

    [Fact]
    public async Task A_refusal_comes_back_as_the_service_s_sentence()
    {
        var (presenter, client) = Make();
        client.FailWith = new PipeCallFailedException("That job is no longer running here.");

        var problem = await presenter.StopJobAsync("01JA", force: false, CancellationToken.None);

        Assert.Equal("That job is no longer running here.", problem);
    }

    [Fact]
    public async Task A_service_that_went_away_mid_action_is_said_in_the_window_s_words()
    {
        var (presenter, client) = Make();
        client.FailWith = new ServiceNotRunningException();

        var problem = await presenter.SetGpuAsync(Uuid, false, CancellationToken.None);

        Assert.Equal(MainWindowPresenter.ServiceDownProblem, problem);
        Assert.DoesNotContain("occiplab-connector run", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_download_actions_use_the_runtime_operations()
    {
        var (presenter, client) = Make();

        await presenter.PauseDownloadAsync("tracking", CancellationToken.None);
        await presenter.ResumeDownloadAsync("tracking", CancellationToken.None);
        await presenter.StopDownloadAsync("tracking", CancellationToken.None);
        await presenter.DownloadAsync("training", CancellationToken.None);

        Assert.Equal(["runtimePause:tracking", "runtimeResume:tracking", "runtimeStop:tracking", "runtimeDownload:training"], client.Calls);
    }

    [Fact]
    public async Task The_pause_menu_sends_no_time_for_until_i_resume_and_a_time_for_the_others()
    {
        var (presenter, client) = Make();

        await presenter.PauseAsync(PauseChoice.UntilResumed, CancellationToken.None);
        await presenter.PauseAsync(PauseChoice.OneHour, CancellationToken.None);
        await presenter.PauseAsync(PauseChoice.UntilTomorrow, CancellationToken.None);
        await presenter.ResumeAsync(CancellationToken.None);

        Assert.Equal("pause", client.Calls[0]);
        Assert.StartsWith("pause:", client.Calls[1], StringComparison.Ordinal);
        Assert.StartsWith("pause:", client.Calls[2], StringComparison.Ordinal);
        Assert.Equal("resume", client.Calls[3]);
    }

    [Fact]
    public async Task The_downloads_tracker_follows_every_refresh()
    {
        var (presenter, client) = Make(Status([Runtime("training", RuntimePhase.Downloading)]));
        await presenter.RefreshAsync(CancellationToken.None);

        client.Status = Status([Runtime("training", RuntimePhase.Ready)]);
        await presenter.RefreshAsync(CancellationToken.None);

        Assert.Equal(["training"], presenter.Downloads.Finished.Select(r => r.Role).ToArray());
    }

    [Theory]
    [InlineData(ElevatedOutcome.Done, null)]
    [InlineData(ElevatedOutcome.Cancelled, "Detaching was cancelled. Nothing changed.")]
    public void An_elevated_start_that_did_not_finish_is_said_in_words(ElevatedOutcome outcome, string? expected)
    {
        Assert.Equal(expected, MainWindowPresenter.Describe(new ElevatedResult(outcome), "Detaching"));
    }

    [Fact]
    public void A_missing_program_and_a_failure_are_said_without_a_path_or_a_stack_trace()
    {
        var missing = MainWindowPresenter.Describe(new ElevatedResult(ElevatedOutcome.ProgramMissing), "Detaching");
        var failed = MainWindowPresenter.Describe(new ElevatedResult(ElevatedOutcome.Failed, 5), "Starting the service");

        Assert.Equal("Detaching could not start: the connector's program was not found next to this window.", missing);
        Assert.Equal("Starting the service did not finish (code 5). See the connector's log, or run `occiplab-connector doctor`.", failed);
    }

    private static ActivitySpec Spec(string key) => new(
        key,
        $"Running {key}...",
        $"The running detail for {key}",
        $"The running footer for {key}",
        $"Done {key}",
        $"The done detail for {key}",
        $"Failed {key}");

    [Fact]
    public async Task RunAsync_sets_the_current_action_while_the_work_runs_and_marks_it_done()
    {
        var (presenter, _) = Make();
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var task = presenter.RunAsync(Spec("pause"), () => gate.Task);

        Assert.Equal(ActivityPhase.Running, presenter.Activity.Current!.Phase);
        Assert.True(presenter.Activity.IsRunning("pause"));
        Assert.Equal(BellState.Busy, presenter.Activity.View().Bell);

        gate.SetResult(null);
        var outcome = await task;

        Assert.NotNull(outcome);
        Assert.Null(outcome!.Problem);
        Assert.Equal(ActivityPhase.Done, presenter.Activity.Current!.Phase);
        Assert.False(presenter.Activity.IsRunning("pause"));
    }

    [Fact]
    public async Task RunAsync_ignores_a_second_call_with_the_same_key_while_running()
    {
        var (presenter, _) = Make();
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workCount = 0;

        var first = presenter.RunAsync(Spec("pause"), async () =>
        {
            workCount++;
            await gate.Task;
            return null;
        });

        var second = await presenter.RunAsync(Spec("pause"), async () =>
        {
            workCount++;
            return null;
        });

        Assert.Null(second);
        Assert.Equal(1, workCount);

        gate.SetResult(null);
        var outcome = await first;
        Assert.NotNull(outcome);
        Assert.Equal(1, workCount);
    }

    [Fact]
    public async Task RunAsync_with_a_refusal_marks_it_failed_with_the_sentence_and_returns_it()
    {
        var (presenter, _) = Make();

        var outcome = await presenter.RunAsync(Spec("pause"), () => Task.FromResult<string?>("That job is no longer running here."));

        Assert.NotNull(outcome);
        Assert.Equal("That job is no longer running here.", outcome!.Problem);
        Assert.Equal(ActivityPhase.Failed, presenter.Activity.Current!.Phase);
        Assert.Equal("That job is no longer running here.", presenter.Activity.Current!.Problem);
        Assert.True(presenter.Activity.View().CanRetry);
        Assert.False(presenter.Activity.IsRunning("pause"));
    }

    [Fact]
    public async Task RunAsync_when_the_work_throws_marks_it_failed_and_rethrows_and_frees_the_key()
    {
        var (presenter, _) = Make();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => presenter.RunAsync(Spec("pause"), () => throw new InvalidOperationException("boom")));

        Assert.False(presenter.Activity.IsRunning("pause"));
        Assert.Equal(ActivityPhase.Failed, presenter.Activity.Current!.Phase);
        Assert.Equal("The window could not finish that. See the window's log.", presenter.Activity.Current!.Problem);
    }

    [Fact]
    public async Task RunAsync_allows_the_same_action_again_after_it_finished()
    {
        var (presenter, _) = Make();

        var first = await presenter.RunAsync(Spec("pause"), () => Task.FromResult<string?>(null));
        Assert.NotNull(first);

        var second = await presenter.RunAsync(Spec("pause"), () => Task.FromResult<string?>(null));

        Assert.NotNull(second);
        Assert.Null(second!.Problem);
        Assert.Equal(ActivityPhase.Done, presenter.Activity.Current!.Phase);
        Assert.False(presenter.Activity.IsRunning("pause"));
    }
}
