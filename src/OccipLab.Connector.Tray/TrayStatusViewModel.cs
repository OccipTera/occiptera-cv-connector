using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Tray;

/// <summary>
/// Which icon the tray shows. The state is always told in words as well (04 section 2a): the icon is a shortcut, never the only
/// signal.
/// </summary>
public enum TrayIcon
{
    NotPaired,
    Idle,
    Busy,
    Preparing,
    Paused,
    NeedsAttention,
    ServiceNotRunning,
}

/// <summary>
/// What the tray's menu offers right now (04 section 2a). The tray is an interactive caller of the pipe: it may pause, resume,
/// stop, pair (while not paired), run checks and open the logs. Re-pairing and unpairing need an elevated administrator, so the
/// tray offers neither.
/// </summary>
public sealed record TrayMenu(
    bool CanPause,
    bool CanResume,
    bool CanStopCurrentRun,
    bool CanPair,
    bool CanOpenOccipLab,
    bool CanShowLogs,
    bool CanRunChecks,
    bool CanQuit,
    bool CanOpenWindow = true,
    string? DownloadsLabel = null);

/// <summary>
/// The tray's whole view of the service, mapped from the pipe's <see cref="StatusDto"/> (04 section 2a): icon, tooltip and menu
/// for each state. Pure, so every state is unit-tested without a desktop.
/// </summary>
public sealed class TrayStatusViewModel
{
    /// <summary>The name the tray uses in its tooltip and its windows.</summary>
    public const string AppTitle = "OccipLab Connector";

    /// <summary>The state line of the menu, in words.</summary>
    public string StateLabel { get; }

    /// <summary>The detail line under the state, in words.</summary>
    public string StateDetail { get; }

    /// <summary>0 to 100, or null when there is no progress to show.</summary>
    public double? ProgressPercent { get; }

    public TrayIcon Icon { get; }

    /// <summary>The tooltip of the icon: the state, in words; the menu carries the detail.</summary>
    public string Tooltip { get; }

    public TrayMenu Menu { get; }

    /// <summary>True while the icon should flash: needs attention, and only then (toasts are for this state alone).</summary>
    public bool NeedsAttention { get; }

    /// <summary>The service's status this view was made from; null for the view of a service that is not running.</summary>
    public StatusDto? Status { get; }

    private readonly record struct View(string Label, string Detail, double? Progress, TrayIcon Icon, TrayMenu Menu, bool Attention);

    private TrayStatusViewModel(View view)
    {
        StateLabel = view.Label;
        StateDetail = view.Detail;
        ProgressPercent = view.Progress;
        Icon = view.Icon;
        // The icon's tooltip is short - Windows shows at most 63 characters and the menu carries the full detail.
        Tooltip = $"{AppTitle}: {view.Label}";
        Menu = view.Menu;
        NeedsAttention = view.Attention;
    }

    public TrayStatusViewModel(StatusDto status)
        : this(Build(status))
    {
        Status = status;
    }

    /// <summary>The view while the service's pipe is not there: the tray says so in words and offers only to quit.</summary>
    public static TrayStatusViewModel ServiceNotRunning() => new(new View(
        "Service not running",
        "The connector service is not running. Start it with `occiplab-connector run`, or install it with `occiplab-connector install`.",
        null,
        TrayIcon.ServiceNotRunning,
        new TrayMenu(false, false, false, false, false, false, false, true, CanOpenWindow: true, DownloadsLabel: null),
        false));

    private static View Build(StatusDto status)
    {
        var (label, detail, progress, icon) = status.State switch
        {
            ConnectorState.NotPaired => (
                "Not paired",
                "Pair this computer with a code from the web app.",
                null,
                TrayIcon.NotPaired),

            ConnectorState.Idle => (
                "Idle",
                TrayStateWords.Idle(status),
                null,
                TrayIcon.Idle),

            ConnectorState.Busy => (
                "Busy",
                TrayStateWords.Busy(status),
                status.CurrentRun?.ProgressPercent,
                TrayIcon.Busy),

            ConnectorState.Preparing => (
                "Preparing",
                TrayStateWords.Preparing(status),
                TrayStateWords.PreparingProgress(status),
                TrayIcon.Preparing),

            ConnectorState.Paused => (
                "Paused",
                TrayStateWords.Paused(status),
                null,
                TrayIcon.Paused),

            ConnectorState.NeedsAttention => (
                "Needs attention",
                status.Attention ?? "Something needs attention. Run checks to see what.",
                null,
                TrayIcon.NeedsAttention),

            _ => throw new ArgumentOutOfRangeException(nameof(status), status.State, "Unknown state."),
        };

        var menu = new TrayMenu(
            CanPause: status.State is ConnectorState.Idle or ConnectorState.Busy or ConnectorState.Preparing,
            CanResume: status.State == ConnectorState.Paused,
            CanStopCurrentRun: status.State is ConnectorState.Busy or ConnectorState.Preparing,
            CanPair: status.State == ConnectorState.NotPaired,
            CanOpenOccipLab: !string.IsNullOrEmpty(status.WebUrl),
            CanShowLogs: true,
            CanRunChecks: true,
            CanQuit: true,
            CanOpenWindow: true,
            DownloadsLabel: DownloadsLabel(status));

        return new View(label, detail, progress, icon, menu, status.State == ConnectorState.NeedsAttention);
    }

    /// <summary>"1 active" while runtimes are queued, downloading, paused, being checked or updated; null when none are.</summary>
    private static string? DownloadsLabel(StatusDto status)
    {
        var active = status.Runtimes?.Count(r => r.Phase is RuntimePhase.Queued or RuntimePhase.Downloading or RuntimePhase.Paused
            or RuntimePhase.Verifying or RuntimePhase.Updating) ?? 0;
        return active > 0 ? $"{active} active" : null;
    }
}

/// <summary>The detail lines, in words, for the states that carry more than the state itself.</summary>
internal static class TrayStateWords
{
    public static string Idle(StatusDto status)
    {
        var gpus = string.Join(", ", status.Gpus.Select(g => $"{g.Name}, {Math.Max(g.FreeVramMb / 1024, 0)} GB free"));
        return gpus.Length == 0 ? "Ready for work." : $"Ready for work - {gpus}.";
    }

    public static string Busy(StatusDto status)
    {
        var run = status.CurrentRun;
        if (run is null)
        {
            return "Running a job.";
        }

        var percent = run.ProgressPercent is >= 0 and <= 100 ? $" - {Math.Round(run.ProgressPercent):0}%" : string.Empty;
        return $"Running \"{run.JobName}\"{percent}.";
    }

    public static string Preparing(StatusDto status)
    {
        var preparing = status.Preparing;
        if (preparing is null)
        {
            return "Downloading the runtime before the first run.";
        }

        var totalGb = Math.Round(preparing.TotalMb / 1024.0, 1);
        var doneGb = Math.Round(preparing.DoneMb / 1024.0, 1);
        return $"One-time download of the {preparing.Role} runtime - {doneGb} of {totalGb} GB.";
    }

    public static double? PreparingProgress(StatusDto status)
    {
        var preparing = status.Preparing;
        return preparing is { TotalMb: > 0 } ? Math.Clamp(preparing.DoneMb * 100.0 / preparing.TotalMb, 0, 100) : null;
    }

    public static string Paused(StatusDto status)
    {
        return status.PausedUntil is { } until
            ? $"No new work until {until.ToLocalTime():HH:mm}. Resume any time."
            : "No new work until you resume.";
    }
}
