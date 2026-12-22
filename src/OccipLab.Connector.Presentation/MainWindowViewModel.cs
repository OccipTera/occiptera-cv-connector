using System.Globalization;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Presentation;

/// <summary>Which body the main window shows: the three cards, the pairing hero, or the service-down view.</summary>
public enum MainWindowMode
{
    Cards,
    NotPaired,
    ServiceNotRunning,
}

/// <summary>The tone of the window's one notice band.</summary>
public enum NoticeKind
{
    Info,
    Warning,
    Error,
}

/// <summary>The window's title line: the machine, the state in words, the icon to draw and the account line.</summary>
public sealed record HeaderView(string MachineName, string StateWord, string IconKey, string Account);

/// <summary>The one notice band the window shows, if any.</summary>
public sealed record NoticeView(NoticeKind Kind, string Text, string? PrimaryAction);

/// <summary>One GPU card row, in words and with the on/off state the window draws.</summary>
public sealed record GpuRow(
    string? Uuid,
    string Name,
    string Detail,
    string StatusWord,
    string StatusKey,
    bool IsOn,
    string? Note,
    string? InUseKind = null,
    string? InUseJobName = null);

/// <summary>One job row: what it is, how far it is, when it started and which stop the window offers.</summary>
public sealed record JobRow(
    string AttemptId,
    string KindWord,
    string Name,
    string Stage,
    double? Percent,
    bool IsPreparing,
    bool IsStopping,
    string Started,
    bool CanStop,
    bool CanForceStop);

/// <summary>One runtime row: its name, its download state in words and whether the window offers to download it.</summary>
public sealed record RuntimeRow(string Role, string Name, string StatusText, string StatusKey, double? Percent, bool CanDownload);

/// <summary>
/// The main window's whole view of the service, mapped from the pipe's <see cref="StatusDto"/> (04 section 2a): header,
/// the one notice, the GPUs, the jobs and the runtimes, in words. Pure, so every state is unit-tested without a desktop.
/// </summary>
public sealed class MainWindowViewModel
{
    public MainWindowMode Mode { get; }

    public HeaderView Header { get; }

    /// <summary>The one notice the window shows, or null when there is none.</summary>
    public NoticeView? Notice { get; }

    public IReadOnlyList<GpuRow> Gpus { get; }

    /// <summary>True when there is at least one GPU and none of them is on.</summary>
    public bool AllGpusOff { get; }

    /// <summary>The line under the GPUs when every one of them is off.</summary>
    public string AllGpusOffText { get; }

    public IReadOnlyList<JobRow> Jobs { get; }

    /// <summary>The line in the jobs card when no job runs.</summary>
    public string JobsEmptyText { get; }

    public IReadOnlyList<RuntimeRow> Runtimes { get; }

    /// <summary>How many runtimes are being fetched: the badge on the downloads button.</summary>
    public int DownloadsBadge { get; }

    /// <summary>The line on the not-paired hero: the GPU this computer would offer, or null when none was found.</summary>
    public string? HeroGpuLine { get; }

    public bool CanPause { get; }

    public bool CanResume { get; }

    public bool DownloadsEnabled { get; }

    public MainWindowViewModel(StatusDto status)
    {
        Mode = status.State == ConnectorState.NotPaired ? MainWindowMode.NotPaired : MainWindowMode.Cards;
        Header = BuildHeader(status);
        Notice = BuildNotice(status);
        Gpus = status.Gpus.Select(g => BuildGpu(g, status.Runs)).ToList();
        HeroGpuLine = BuildHeroLine(status.Gpus);
        AllGpusOff = Gpus.Count > 0 && Gpus.All(g => !g.IsOn);
        AllGpusOffText = "No GPU is on: this computer takes no GPU jobs.";
        Jobs = (status.Runs ?? []).Select(r => BuildJob(r, status.Runtimes)).ToList();
        JobsEmptyText = "No jobs are running here. Jobs you start in the web app on this computer appear here.";
        Runtimes = (status.Runtimes ?? []).Select(BuildRuntime).ToList();
        DownloadsBadge = (status.Runtimes ?? []).Count(r => IsInFlight(r.Phase));
        CanPause = status.State is ConnectorState.Idle or ConnectorState.Busy or ConnectorState.Preparing;
        CanResume = status.State == ConnectorState.Paused;
        DownloadsEnabled = true;
    }

    /// <summary>The view while the service's pipe is not there: the window says so in words and offers to start it. <paramref name="account"/> is the last account line the window showed.</summary>
    public static MainWindowViewModel ServiceNotRunning(string machineName, string? account = null) => new(
        MainWindowMode.ServiceNotRunning,
        new HeaderView(machineName, "Service not running", "down", account ?? "OccipLab Connector"),
        new NoticeView(
            NoticeKind.Error,
            "The connector service is not running. Jobs cannot run until it starts.",
            "start-service"),
        [],
        false,
        "No GPU is on: this computer takes no GPU jobs.",
        [],
        "No jobs are running here. Jobs you start in the web app on this computer appear here.",
        [],
        0,
        false,
        false,
        false);

    private MainWindowViewModel(
        MainWindowMode mode,
        HeaderView header,
        NoticeView? notice,
        IReadOnlyList<GpuRow> gpus,
        bool allGpusOff,
        string allGpusOffText,
        IReadOnlyList<JobRow> jobs,
        string jobsEmptyText,
        IReadOnlyList<RuntimeRow> runtimes,
        int downloadsBadge,
        bool canPause,
        bool canResume,
        bool downloadsEnabled)
    {
        Mode = mode;
        Header = header;
        Notice = notice;
        Gpus = gpus;
        AllGpusOff = allGpusOff;
        AllGpusOffText = allGpusOffText;
        Jobs = jobs;
        JobsEmptyText = jobsEmptyText;
        Runtimes = runtimes;
        DownloadsBadge = downloadsBadge;
        CanPause = canPause;
        CanResume = canResume;
        DownloadsEnabled = downloadsEnabled;
        HeroGpuLine = null;
    }

    private static HeaderView BuildHeader(StatusDto status)
    {
        var (stateWord, iconKey) = status.State switch
        {
            ConnectorState.Idle => ("Idle", "idle"),
            ConnectorState.Busy => ("Busy", "busy"),
            ConnectorState.Preparing => ("Preparing", "preparing"),
            ConnectorState.Paused => ("Paused", "paused"),
            ConnectorState.NeedsAttention => ("Needs attention", "attention"),
            ConnectorState.NotPaired => ("Not paired", "unpaired"),
            _ => throw new ArgumentOutOfRangeException(nameof(status), status.State, "Unknown state."),
        };

        var account = status.State == ConnectorState.NotPaired
            ? $"Not paired with OccipLab · connector {status.ConnectorVersion}"
            : $"Paired with OccipLab · connector {status.ConnectorVersion}";

        return new HeaderView(status.MachineName, stateWord, iconKey, account);
    }

    private static NoticeView? BuildNotice(StatusDto status)
    {
        if (status.State == ConnectorState.NeedsAttention)
        {
            return new NoticeView(
                NoticeKind.Warning,
                status.Attention ?? "Something needs attention. Run checks to see what.",
                null);
        }

        var missing = (status.Runtimes ?? []).Where(r => r.Phase == RuntimePhase.Missing).ToList();
        if (missing.Count > 0)
        {
            var roles = missing.Select(r => r.Role).ToList();
            var words = roles.Select((role, i) => i == 0 ? Format.Capitalise(role) : role.ToLowerInvariant()).ToList();
            var joined = words.Count == 1
                ? words[0]
                : $"{string.Join(", ", words[..^1])} and {words[^1]}";
            var size = Format.Gb(missing.Sum(r => r.MissingBytes));
            return words.Count == 1
                ? new NoticeView(
                    NoticeKind.Info,
                    $"{joined} needs a one-time download before its first job ({size}).",
                    "download-runtimes")
                : new NoticeView(
                    NoticeKind.Info,
                    $"{joined} need a one-time download before their first job ({size}). Download now so jobs start without waiting.",
                    "download-runtimes");
        }

        if (status.State == ConnectorState.Paused && status.PausedUntil is { } until)
        {
            var time = TimeZoneInfo.ConvertTime(until, TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture);
            return new NoticeView(NoticeKind.Info, $"No new work until {time}. Jobs that are already running keep going.", null);
        }

        return null;
    }

    private static string? BuildHeroLine(IReadOnlyList<GpuStatus> gpus)
    {
        if (gpus.Count == 0)
        {
            return null;
        }

        var first = gpus[0];
        var name = first.Name.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase) ? first.Name[7..] : first.Name;
        var line = $"Found {name} ({Math.Round(first.VramMb / 1024.0).ToString("0", CultureInfo.InvariantCulture)} GB)";
        if (!string.IsNullOrEmpty(first.Driver))
        {
            line += $", driver {first.Driver}";
        }

        return gpus.Count > 1 ? $"{line} and {gpus.Count - 1} more" : line;
    }

    private static GpuRow BuildGpu(GpuStatus gpu, IReadOnlyList<RunStatus>? runs)
    {
        var detail = $"{Math.Round(gpu.VramMb / 1024.0).ToString("0", CultureInfo.InvariantCulture)} GB · "
            + $"{(gpu.FreeVramMb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} GB free"
            + (string.IsNullOrEmpty(gpu.Driver) ? string.Empty : $" · driver {gpu.Driver}");

        string statusWord, statusKey;
        string? note;
        if (!gpu.Enabled)
        {
            (statusWord, statusKey, note) = ("Turned off", "off", "OccipLab will not send jobs to this GPU.");
        }
        else if (!string.IsNullOrEmpty(gpu.InUseBy))
        {
            (statusWord, statusKey, note) = ($"In use by {Format.KindWord(gpu.InUseBy!)}", "use", null);
        }
        else if (gpu.FreeVramMb < 1024)
        {
            (statusWord, statusKey, note) = ("Busy with other apps", "apps",
                "Free memory is below the minimum for a job. It is available again when other apps let go of it.");
        }
        else
        {
            (statusWord, statusKey, note) = ("Available", "ok", null);
        }

        var holder = string.IsNullOrEmpty(gpu.InUseBy)
            ? null
            : (runs ?? []).FirstOrDefault(r => string.Equals(r.Kind, gpu.InUseBy, StringComparison.OrdinalIgnoreCase));
        return new GpuRow(
            gpu.Uuid, gpu.Name, detail, statusWord, statusKey, gpu.Enabled, note,
            string.IsNullOrEmpty(gpu.InUseBy) ? null : Format.KindWord(gpu.InUseBy!), holder?.JobName);
    }

    private static JobRow BuildJob(RunStatus run, IReadOnlyList<RuntimeStatus>? runtimes)
    {
        var name = string.IsNullOrEmpty(run.JobName) ? run.AttemptId : run.JobName;
        var started = $"started {TimeZoneInfo.ConvertTime(run.StartedAt, TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture)}";

        string stage;
        double? percent;
        switch (run.Phase)
        {
            case RunPhase.Stopping:
                stage = "Stopping... the job has up to 60 s to save its work";
                percent = run.Percent;
                break;

            case RunPhase.Preparing:
                var download = (runtimes ?? []).FirstOrDefault(r =>
                    r.WaitingJobKind is { } kind
                    && string.Equals(kind, run.Kind, StringComparison.OrdinalIgnoreCase)
                    && IsInFlight(r.Phase));
                if (download is null)
                {
                    stage = "Preparing";
                    percent = run.Percent;
                }
                else
                {
                    var downloadPercent = DownloadPercent(download);
                    stage = $"Waiting for the {download.Role} runtime download · {Format.Percent(downloadPercent)}";
                    percent = downloadPercent;
                }
                break;

            default:
                if (run.Stage is { Length: > 0 } stageText)
                {
                    stage = run.CurrentFrame is { } current && run.TotalFrames is { } total
                        ? $"{Format.Capitalise(stageText)} {current.ToString("N0", CultureInfo.InvariantCulture)} of {total.ToString("N0", CultureInfo.InvariantCulture)}"
                        : Format.Capitalise(stageText);
                }
                else
                {
                    stage = "Running";
                }
                percent = run.Percent;
                break;
        }

        return new JobRow(
            run.AttemptId,
            Format.KindWord(run.Kind),
            name,
            stage,
            percent,
            run.Phase == RunPhase.Preparing,
            run.Phase == RunPhase.Stopping,
            started,
            run.Phase != RunPhase.Stopping,
            run.Phase == RunPhase.Stopping);
    }

    private static RuntimeRow BuildRuntime(RuntimeStatus runtime)
    {
        var name = $"{Format.Capitalise(runtime.Role)} runtime {runtime.Version}";

        string statusText, statusKey;
        double? percent;
        bool canDownload;
        switch (runtime.Phase)
        {
            case RuntimePhase.Ready:
                (statusText, statusKey, percent, canDownload) = ("Ready (downloaded and verified)", "ready", null, false);
                break;

            case RuntimePhase.Missing:
                (statusText, statusKey, percent, canDownload) =
                    ($"Not downloaded · {Format.Gb(runtime.MissingBytes > 0 ? runtime.MissingBytes : runtime.TotalBytes)}", "missing", null, true);
                break;

            case RuntimePhase.Paused:
                (statusText, statusKey, percent, canDownload) =
                    ($"Paused · {Format.GbNumber(runtime.DoneBytes)} of {Format.Gb(runtime.TotalBytes)} · {Format.Percent(DownloadPercent(runtime))}", "paused", DownloadPercent(runtime), false);
                break;

            case RuntimePhase.Queued:
                (statusText, statusKey, percent, canDownload) =
                    ($"Waiting · {Format.GbNumber(runtime.DoneBytes)} of {Format.Gb(runtime.TotalBytes)} · {Format.Percent(DownloadPercent(runtime))}", "downloading", DownloadPercent(runtime), false);
                break;

            case RuntimePhase.Verifying:
                (statusText, statusKey, percent, canDownload) =
                    ($"Checking the download... · {Format.Gb(runtime.TotalBytes)}", "downloading", DownloadPercent(runtime), false);
                break;

            case RuntimePhase.Downloading or RuntimePhase.Updating:
                (statusText, statusKey, percent, canDownload) =
                    ($"Downloading · {Format.GbNumber(runtime.DoneBytes)} of {Format.Gb(runtime.TotalBytes)} · {Format.Percent(DownloadPercent(runtime))}"
                        + $" · {(runtime.BytesPerSecond > 0 ? Format.Speed(runtime.BytesPerSecond) : DownloadsViewModel.MeasuringSpeed)}"
                        + (Format.TimeLeft(runtime.TotalBytes - runtime.DoneBytes, runtime.BytesPerSecond) is { } left ? $" · {left}" : string.Empty),
                        "downloading", DownloadPercent(runtime), false);
                break;

            case RuntimePhase.Failed:
                (statusText, statusKey, percent, canDownload) =
                    ("Download failed" + (string.IsNullOrEmpty(runtime.Problem) ? string.Empty : $": {runtime.Problem}"), "failed", null, true);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(runtime), runtime.Phase, "Unknown runtime phase.");
        }

        return new RuntimeRow(runtime.Role, name, statusText, statusKey, percent, canDownload);
    }

    /// <summary>The phases while a runtime is being fetched: the badge and the jobs' "waiting for" line both count them.</summary>
    private static bool IsInFlight(RuntimePhase phase) =>
        phase is RuntimePhase.Queued or RuntimePhase.Downloading or RuntimePhase.Paused or RuntimePhase.Verifying or RuntimePhase.Updating;

    private static double DownloadPercent(RuntimeStatus runtime) =>
        runtime.TotalBytes > 0 ? runtime.DoneBytes * 100.0 / runtime.TotalBytes : 0;
}
