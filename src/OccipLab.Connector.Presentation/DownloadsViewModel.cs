using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Presentation;

/// <summary>One download in the window's downloads list, in words and with the actions the state allows.</summary>
public sealed record DownloadRow(
    string Role,
    string Title,
    string Detail,
    double? Percent,
    bool IsIndeterminate,
    bool IsPaused,
    bool IsFailed,
    bool IsFinished,
    bool CanPause,
    string? PauseDisabledReason,
    bool CanResume,
    bool CanRetry,
    bool CanStop,
    bool StopNeedsConfirm,
    string? JobNote,
    string? WaitingJobKind = null,
    string? WaitingJobName = null);

/// <summary>
/// The downloads window's view of the service's runtimes: the downloads in flight (or failed) and the ones already done.
/// Pure, so every state is unit-tested without a desktop.
/// </summary>
public sealed class DownloadsViewModel
{
    public IReadOnlyList<DownloadRow> Rows { get; }

    public IReadOnlyList<DownloadRow> FinishedRows { get; }

    public bool IsEmpty => Rows.Count == 0 && FinishedRows.Count == 0;

    /// <summary>The tooltip of a Pause that is not available because a job waits for the download.</summary>
    public const string PauseUnavailableTip = "Pause is not available while a job waits for this download";

    /// <summary>The line under a download a job waits for (the mock's second note).</summary>
    public const string PauseUnavailableNote = "Pause is not available until the job has what it needs.";

    public string EmptyText { get; } = "Nothing is downloading. Runtimes download here before their first job.";

    public DownloadsViewModel(StatusDto status, IReadOnlyList<RuntimeStatus>? finished = null)
    {
        Rows = (status.Runtimes ?? []).Where(r => r.Phase is RuntimePhase.Queued
                or RuntimePhase.Downloading
                or RuntimePhase.Paused
                or RuntimePhase.Verifying
                or RuntimePhase.Updating
                or RuntimePhase.Failed)
            .Select(r => BuildRow(r, status.Runs))
            .ToList();

        FinishedRows = (finished ?? [])
            .Select(r => new DownloadRow(
                r.Role,
                Title(r),
                "Ready",
                100,
                false,
                false,
                false,
                true,
                false,
                null,
                false,
                false,
                false,
                false,
                null))
            .ToList();
    }

    /// <summary>Shown in place of the speed while there is none to show yet, so a downloading row always has a speed part.</summary>
    public const string MeasuringSpeed = "Measuring speed...";

    private static string Title(RuntimeStatus runtime) =>
        $"{Format.Capitalise(runtime.Role)} runtime {runtime.Version}";

    private static DownloadRow BuildRow(RuntimeStatus runtime, IReadOnlyList<RunStatus>? runs)
    {
        var waiting = !string.IsNullOrEmpty(runtime.WaitingJobKind);
        var downloading = runtime.Phase is RuntimePhase.Downloading or RuntimePhase.Updating;

        var detail = runtime.Phase switch
        {
            RuntimePhase.Downloading or RuntimePhase.Updating =>
                $"{Format.GbNumber(runtime.DoneBytes)} of {Format.Gb(runtime.TotalBytes)}"
                + $" · {(runtime.BytesPerSecond > 0 ? Format.Speed(runtime.BytesPerSecond) : MeasuringSpeed)}"
                + (TimeLeft(runtime) is { } left ? $" · {left}" : string.Empty),

            RuntimePhase.Queued => "Waiting",
            RuntimePhase.Paused => $"Paused at {Format.GbNumber(runtime.DoneBytes)} of {Format.Gb(runtime.TotalBytes)}",
            RuntimePhase.Verifying => "Checking the download...",
            RuntimePhase.Failed => runtime.Problem is { Length: > 0 }
                ? $"The download failed: {runtime.Problem.TrimEnd('.', ' ')}. It resumes from {Format.Gb(runtime.DoneBytes)}."
                : $"The download failed. It resumes from {Format.Gb(runtime.DoneBytes)}.",
            _ => throw new ArgumentOutOfRangeException(nameof(runtime), runtime.Phase, "Unknown download phase."),
        };

        return new DownloadRow(
            runtime.Role,
            Title(runtime),
            detail,
            runtime.Phase == RuntimePhase.Verifying ? null : Percent(runtime),
            runtime.Phase == RuntimePhase.Verifying,
            runtime.Phase == RuntimePhase.Paused,
            runtime.Phase == RuntimePhase.Failed,
            false,
            downloading && !waiting,
            downloading && waiting ? "A job is waiting for this download" : null,
            runtime.Phase == RuntimePhase.Paused,
            runtime.Phase == RuntimePhase.Failed,
            runtime.Phase != RuntimePhase.Verifying,
            waiting,
            waiting ? $"A {runtime.WaitingJobKind} job is waiting for this download" : null,
            waiting ? runtime.WaitingJobKind : null,
            waiting
                ? (runs ?? []).FirstOrDefault(r => r.Phase == RunPhase.Preparing
                    && string.Equals(r.Kind, runtime.WaitingJobKind, StringComparison.OrdinalIgnoreCase))?.JobName
                : null);
    }

    private static string? TimeLeft(RuntimeStatus runtime) =>
        Format.TimeLeft(runtime.TotalBytes - runtime.DoneBytes, runtime.BytesPerSecond);

    private static double Percent(RuntimeStatus runtime) =>
        runtime.TotalBytes > 0 ? Math.Clamp(runtime.DoneBytes * 100.0 / runtime.TotalBytes, 0, 100) : 0;
}
