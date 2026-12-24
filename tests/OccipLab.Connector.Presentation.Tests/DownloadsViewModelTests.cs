using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;

namespace OccipLab.Connector.Presentation.Tests;

/// <summary>The downloads window's view of the service: one test per state of the mock, in the mock's exact words.</summary>
public sealed class DownloadsViewModelTests
{
    private const long Gb = 1073741824;

    private static StatusDto Status(IReadOnlyList<RuntimeStatus>? runtimes) => new(
        ConnectorState.Idle, "Desk PC", "Desk PC", true, false, null,
        [new GpuStatus("GeForce RTX 3090", 24576, 21504)], null, null, null, "0.1.0",
        Runtimes: runtimes);

    private static RuntimeStatus Runtime(
        string role,
        string version,
        RuntimePhase phase,
        long doneBytes,
        long totalBytes,
        long bytesPerSecond = 0,
        string? waitingJobKind = null,
        string? problem = null) => new(role, version, phase, doneBytes, totalBytes, totalBytes - doneBytes, bytesPerSecond, waitingJobKind, problem);

    [Fact]
    public void Active_says_the_download_the_paused_one_and_the_waiting_one_in_the_mock_s_words()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Downloading, (long)(1.8 * Gb), (long)(3.1 * Gb), 25795379),
            Runtime("tracking", "1.4.0", RuntimePhase.Paused, (long)(1.2 * Gb), (long)(3.1 * Gb)),
            Runtime("shared", "2.1.0", RuntimePhase.Queued, 0, (long)(3.1 * Gb)),
        ]));

        Assert.Equal(3, view.Rows.Count);
        Assert.False(view.IsEmpty);

        var downloading = view.Rows[0];
        Assert.Equal("Training runtime 1.2.0", downloading.Title);
        Assert.Equal("1.8 of 3.1 GB · 24.6 MB/s · about 1 min left", downloading.Detail);
        Assert.True(downloading.CanPause);
        Assert.True(downloading.CanStop);
        Assert.False(downloading.CanResume);
        Assert.False(downloading.CanRetry);
        Assert.InRange(downloading.Percent!.Value, 57, 59);

        var paused = view.Rows[1];
        Assert.Equal("Tracking runtime 1.4.0", paused.Title);
        Assert.Equal("Paused at 1.2 of 3.1 GB", paused.Detail);
        Assert.True(paused.IsPaused);
        Assert.True(paused.CanResume);
        Assert.False(paused.CanPause);
        Assert.True(paused.CanStop);

        var queued = view.Rows[2];
        Assert.Equal("Waiting", queued.Detail);
        Assert.Equal(0, queued.Percent);
        Assert.True(queued.CanStop);
    }

    [Fact]
    public void For_job_keeps_downloading_but_refuses_to_pause_and_confirms_a_stop()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Downloading, (long)(0.9 * Gb), (long)(3.1 * Gb), 25795379, waitingJobKind: "training"),
        ]));

        var row = view.Rows[0];
        Assert.False(row.CanPause);
        Assert.Equal("A job is waiting for this download", row.PauseDisabledReason);
        Assert.True(row.StopNeedsConfirm);
        Assert.Equal("A training job is waiting for this download", row.JobNote);
        Assert.True(row.CanStop);
    }

    [Fact]
    public void Verifying_is_indeterminate_and_cannot_be_stopped()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Verifying, (long)(3.1 * Gb), (long)(3.1 * Gb)),
        ]));

        var row = view.Rows[0];
        Assert.True(row.IsIndeterminate);
        Assert.Equal("Checking the download...", row.Detail);
        Assert.Null(row.Percent);
        Assert.False(row.CanStop);
        Assert.False(row.CanPause);
    }

    [Fact]
    public void Failed_says_why_and_from_where_it_resumes_and_offers_to_retry()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Failed, (long)(1.2 * Gb), (long)(3.1 * Gb), problem: "the server could not be reached"),
        ]));

        var row = view.Rows[0];
        Assert.True(row.IsFailed);
        Assert.Equal("The download failed: the server could not be reached. It resumes from 1.2 GB.", row.Detail);
        Assert.True(row.CanRetry);
        Assert.True(row.CanStop);
    }

    [Fact]
    public void Failed_without_a_problem_says_only_that_it_failed()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Failed, (long)(1.2 * Gb), (long)(3.1 * Gb)),
        ]));

        Assert.Equal("The download failed. It resumes from 1.2 GB.", view.Rows[0].Detail);
    }

    [Fact]
    public void Done_runtimes_are_finished_rows_that_offer_nothing()
    {
        var view = new DownloadsViewModel(
            Status([Runtime("training", "1.2.0", RuntimePhase.Ready, (long)(3.1 * Gb), (long)(3.1 * Gb))]),
            finished: [
                Runtime("training", "1.2.0", RuntimePhase.Ready, (long)(3.1 * Gb), (long)(3.1 * Gb)),
                Runtime("shared", "2.1.0", RuntimePhase.Ready, (long)(2.0 * Gb), (long)(2.0 * Gb)),
            ]);

        Assert.Empty(view.Rows);
        Assert.Equal(2, view.FinishedRows.Count);

        foreach (var row in view.FinishedRows)
        {
            Assert.Equal("Ready", row.Detail);
            Assert.Equal(100, row.Percent);
            Assert.True(row.IsFinished);
            Assert.False(row.CanPause);
            Assert.False(row.CanResume);
            Assert.False(row.CanRetry);
            Assert.False(row.CanStop);
            Assert.False(row.StopNeedsConfirm);
            Assert.Null(row.JobNote);
            Assert.Null(row.PauseDisabledReason);
        }

        Assert.Equal("Training runtime 1.2.0", view.FinishedRows[0].Title);
        Assert.Equal("Shared runtime 2.1.0", view.FinishedRows[1].Title);
    }

    [Fact]
    public void Empty_says_nothing_is_downloading_in_the_mock_s_words()
    {
        var view = new DownloadsViewModel(Status(null));

        Assert.True(view.IsEmpty);
        Assert.Empty(view.Rows);
        Assert.Empty(view.FinishedRows);
        Assert.Equal("Nothing is downloading. Runtimes download here before their first job.", view.EmptyText);
    }

    [Fact]
    public void Ready_and_missing_runtimes_are_not_downloads_and_do_not_show()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Ready, (long)(3.1 * Gb), (long)(3.1 * Gb)),
            Runtime("tracking", "1.4.0", RuntimePhase.Missing, 0, 0),
        ]));

        Assert.Empty(view.Rows);
        Assert.True(view.IsEmpty);
    }

    [Fact]
    public void A_downloading_row_without_a_speed_yet_says_it_is_measuring()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Downloading, (long)(1.8 * Gb), (long)(3.1 * Gb)),
        ]));

        Assert.Equal("1.8 of 3.1 GB · Measuring speed...", view.Rows[0].Detail);
    }

    [Fact]
    public void A_failed_row_ends_its_cause_with_one_full_stop()
    {
        var view = new DownloadsViewModel(Status([
            Runtime("training", "1.2.0", RuntimePhase.Failed, 0, (long)(3.1 * Gb), problem: "The download did not finish. Try again."),
        ]));

        Assert.Contains("Try again. It resumes from", view.Rows[0].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("..", view.Rows[0].Detail, StringComparison.Ordinal);
    }
}
