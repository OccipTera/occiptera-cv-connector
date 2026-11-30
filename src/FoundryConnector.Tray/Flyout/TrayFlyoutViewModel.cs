using FoundryConnector.Ipc;
using FoundryConnector.Presentation;

namespace FoundryConnector.Tray.Flyout;

/// <summary>What a flyout row does when it is chosen.</summary>
public enum FlyoutAction
{
    Pair,
    OpenWindow,
    Pause,
    Resume,
    StopRun,
    Downloads,
    OpenFoundry,
    ShowLogs,
    RunChecks,
    Quit,
}

/// <summary>The pause lengths the submenu offers.</summary>
public enum PauseChoice
{
    UntilResumed,
    OneHour,
    UntilTomorrow,
}

/// <summary>The colour of the state dot in the flyout's header; the words beside it always say the state.</summary>
public enum FlyoutDot
{
    Muted,
    Success,
    Accent,
    Warning,
    Danger,
}

/// <summary>One row: its words, its icon (a <see cref="Controls.Glyphs"/> name, or null for none), and how it looks.</summary>
public sealed record FlyoutItem(
    FlyoutAction Action,
    string Text,
    string? GlyphKind,
    string? Right = null,
    bool Emphasis = false,
    bool Muted = false,
    bool HasSubmenu = false)
{
    /// <summary>The name a screen reader says: the words and the count beside them.</summary>
    public string AccessibleName => Right is { Length: > 0 } && !HasSubmenu ? $"{Text}, {Right}" : Text;
}

/// <summary>A row, or a line between groups when <see cref="Item"/> is null.</summary>
public sealed record FlyoutEntry(FlyoutItem? Item)
{
    public static readonly FlyoutEntry Separator = new((FlyoutItem?)null);
}

/// <summary>
/// The tray flyout's content for one state of the connector, as the mocks <c>tray-flyout-*.png</c> show it: the header (state dot, "Foundry
/// Connector - state", one detail line, a progress bar when a run or a download has one) and the rows in their order. Pure, so every state is
/// unit-tested without a desktop; the window only draws it.
/// </summary>
public sealed class TrayFlyoutViewModel
{
    public const string PauseUntilResumedText = "Until I resume";
    public const string PauseOneHourText = "For 1 hour";
    public const string PauseUntilTomorrowText = "Until tomorrow";

    public string Title { get; }

    public string Detail { get; }

    /// <summary>0 to 100, or null for no bar.</summary>
    public double? ProgressPercent { get; }

    /// <summary>True for the striped bar (preparing: a one-time download before the first run).</summary>
    public bool StripedProgress { get; }

    public FlyoutDot Dot { get; }

    public IReadOnlyList<FlyoutEntry> Entries { get; }

    public TrayFlyoutViewModel(TrayStatusViewModel view)
    {
        var status = view.Status;
        Dot = DotOf(view.Icon);
        ProgressPercent = view.ProgressPercent ?? (view.Status is { State: ConnectorState.Busy, Runs: { Count: 1 } runs } ? ValidPercent(runs[0].Percent) : null);
        StripedProgress = view.Icon == TrayIcon.Preparing;
        if (status is null)
        {
            Title = TrayStatusViewModel.AppTitle;
            Detail = "Jobs cannot run until it starts.";
            Entries = [Row(Open()), FlyoutEntry.Separator, Row(Quit())];
            return;
        }

        Title = $"{TrayStatusViewModel.AppTitle} · {view.StateLabel}";
        Detail = DetailOf(view, status);
        Entries = status.State == ConnectorState.NotPaired ? NotPairedEntries(view) : PairedEntries(view);
    }

    private static double? ValidPercent(double? percent) => percent is >= 0 and <= 100 ? percent : null;

    private static FlyoutDot DotOf(TrayIcon icon) => icon switch
    {
        TrayIcon.Idle => FlyoutDot.Success,
        TrayIcon.Busy or TrayIcon.Preparing => FlyoutDot.Accent,
        TrayIcon.NeedsAttention => FlyoutDot.Warning,
        TrayIcon.ServiceNotRunning => FlyoutDot.Danger,
        _ => FlyoutDot.Muted,
    };

    private static string DetailOf(TrayStatusViewModel view, StatusDto status) => status.State switch
    {
        ConnectorState.NotPaired => "Pair this computer to run jobs",
        ConnectorState.Idle => IdleDetail(status),
        ConnectorState.Busy => BusyDetail(status),
        ConnectorState.Paused => status.PausedUntil is { } until
            ? $"No new work until {until.ToLocalTime():HH:mm}"
            : "No new work until you resume",
        _ => view.StateDetail,
    };

    private static string IdleDetail(StatusDto status)
    {
        if (status.Gpus.Count == 0)
        {
            return "Waiting for work";
        }

        var on = status.Gpus.Count(g => g.Enabled);
        return on == 0
            ? "Waiting for work · every GPU is off"
            : $"Waiting for work · {on} GPU{(on == 1 ? string.Empty : "s")} on";
    }

    private static string BusyDetail(StatusDto status)
    {
        if (status.Runs is { Count: > 1 } runs)
        {
            return $"{runs.Count} jobs running";
        }

        string kind;
        string? name;
        double? percent;
        if (status.Runs is { Count: 1 } one)
        {
            kind = one[0].Kind;
            name = one[0].JobName;
            percent = one[0].Percent;
        }
        else if (status.CurrentRun is { } current)
        {
            kind = current.Kind;
            name = current.JobName;
            percent = current.ProgressPercent;
        }
        else
        {
            return "Running a job";
        }

        var text = Format.KindWord(kind);
        if (!string.IsNullOrWhiteSpace(name))
        {
            text += $" “{name}”";
        }

        return percent is >= 0 and <= 100 ? $"{text} · {Math.Round(percent.Value):0}%" : text;
    }

    private static List<FlyoutEntry> NotPairedEntries(TrayStatusViewModel view)
    {
        var entries = new List<FlyoutEntry>
        {
            Row(new FlyoutItem(FlyoutAction.Pair, "Pair this computer", "unplug", Emphasis: true)),
            Row(new FlyoutItem(FlyoutAction.OpenWindow, "Open Foundry Connector", "app")),
            FlyoutEntry.Separator,
        };
        AddLogsAndChecks(entries, view.Menu);
        entries.Add(FlyoutEntry.Separator);
        entries.Add(Row(Quit()));
        return entries;
    }

    private static List<FlyoutEntry> PairedEntries(TrayStatusViewModel view)
    {
        var menu = view.Menu;
        var entries = new List<FlyoutEntry> { Row(Open()) };
        if (menu.CanPause)
        {
            entries.Add(Row(new FlyoutItem(FlyoutAction.Pause, "Pause new work", "pause", HasSubmenu: true)));
        }

        if (menu.CanResume)
        {
            entries.Add(Row(new FlyoutItem(FlyoutAction.Resume, "Resume", "play")));
        }

        if (menu.CanStopCurrentRun)
        {
            entries.Add(Row(new FlyoutItem(FlyoutAction.StopRun, "Stop the current run…", "cstop")));
        }

        entries.Add(FlyoutEntry.Separator);
        entries.Add(Row(new FlyoutItem(FlyoutAction.Downloads, "Downloads", "download", Right: menu.DownloadsLabel)));
        if (menu.CanOpenFoundry)
        {
            entries.Add(Row(new FlyoutItem(FlyoutAction.OpenFoundry, "Open Foundry", "ext")));
        }

        AddLogsAndChecks(entries, menu);
        entries.Add(FlyoutEntry.Separator);
        entries.Add(Row(Quit()));
        return entries;
    }

    private static void AddLogsAndChecks(List<FlyoutEntry> entries, TrayMenu menu)
    {
        if (menu.CanShowLogs)
        {
            entries.Add(Row(new FlyoutItem(FlyoutAction.ShowLogs, "Show logs", "file")));
        }

        if (menu.CanRunChecks)
        {
            entries.Add(Row(new FlyoutItem(FlyoutAction.RunChecks, "Run checks", "check")));
        }
    }

    private static FlyoutItem Open() => new(FlyoutAction.OpenWindow, "Open Foundry Connector", "app", Emphasis: true);

    private static FlyoutItem Quit() => new(FlyoutAction.Quit, "Quit tray (the connector keeps running)", null, Muted: true);

    private static FlyoutEntry Row(FlyoutItem item) => new(item);
}
