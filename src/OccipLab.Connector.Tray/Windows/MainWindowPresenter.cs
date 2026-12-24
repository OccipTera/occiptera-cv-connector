using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray.Flyout;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// What the main window does with the service, without a single control in it: the refresh (a view model per tick, or the service-down view), the one
/// notice the person may dismiss ("Later"), and one method per action that goes to the pipe. Every action answers null when it worked and the service's own
/// sentence when it was refused, so the window shows a sentence in place of a stack trace and the tests need no desktop.
/// </summary>
public sealed class MainWindowPresenter(TrayController controller, DownloadsTracker? downloads = null)
{
    /// <summary>The words for a pipe that is not there, in the window (the tray's own message names a command line the window has no use for).</summary>
    public const string ServiceDownProblem = "The connector service is not running. Start it from this window, then try again.";

    private string _machineName = Environment.MachineName;
    private string? _account;

    /// <summary>The runtimes that finished while the window was open, for the downloads popup.</summary>
    public DownloadsTracker Downloads { get; } = downloads ?? new DownloadsTracker();

    /// <summary>What the window is doing right now, for the bell, the popup and the repeat-click guard.</summary>
    public ActivityTracker Activity { get; } = new();

    /// <summary>The service's last status, or null before the first answer and while the service is down.</summary>
    public StatusDto? LastStatus { get; private set; }

    /// <summary>"Later" was chosen on the download notice: it stays hidden until the window is started again.</summary>
    public bool NoticeDismissed { get; private set; }

    /// <summary>The web app's address the service last reported, for the menu's "Open OccipLab".</summary>
    public string? WebUrl => controller.WebUrl;

    /// <summary>Asks the service for its status. A service that is not there is the service-down view, not an error.</summary>
    public async Task<MainWindowViewModel> RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            // No ConfigureAwait(false): the state below is read by the window's thread and must be written on it.
            var status = await controller.GetStatusAsync(cancellationToken);
            LastStatus = status;
            _machineName = status.MachineName;
            Downloads.Observe(status);
            var view = new MainWindowViewModel(status);
            _account = view.Header.Account;
            return view;
        }
        catch (ServiceNotRunningException)
        {
            LastStatus = null;
            return MainWindowViewModel.ServiceNotRunning(_machineName, _account);
        }
    }

    /// <summary>The notice to draw: the view's own, except the download notice after "Later".</summary>
    public NoticeView? VisibleNotice(MainWindowViewModel view) =>
        view.Notice is { PrimaryAction: "download-runtimes" } && NoticeDismissed ? null : view.Notice;

    public void DismissDownloadNotice() => NoticeDismissed = true;

    /// <summary>The roles the notice and the runtime rows can download: missing, or failed before.</summary>
    public IReadOnlyList<string> RolesToDownload() =>
        (LastStatus?.Runtimes ?? [])
            .Where(r => r.Phase is RuntimePhase.Missing or RuntimePhase.Failed)
            .Select(r => r.Role)
            .ToList();

    public Task<string?> SetGpuAsync(string uuid, bool enabled, CancellationToken cancellationToken) =>
        Do(() => controller.SetGpuEnabledAsync(uuid, enabled, cancellationToken));

    /// <summary>Stop a job, or end it at once with <paramref name="force"/>. A run that is already gone is the service's sentence, not a failure of the window.</summary>
    public Task<string?> StopJobAsync(string attemptId, bool force, CancellationToken cancellationToken) =>
        Do(() => controller.StopRunAsync(attemptId, force, cancellationToken));

    /// <summary>"Download now": every missing runtime, one after the other (the service queues them and fetches one at a time).</summary>
    public async Task<string?> DownloadAllAsync(CancellationToken cancellationToken)
    {
        foreach (var role in RolesToDownload())
        {
            if (await Do(() => controller.RuntimeDownloadAsync(role, cancellationToken)).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    public Task<string?> DownloadAsync(string role, CancellationToken cancellationToken) =>
        Do(() => controller.RuntimeDownloadAsync(role, cancellationToken));

    public Task<string?> PauseDownloadAsync(string role, CancellationToken cancellationToken) =>
        Do(() => controller.RuntimePauseAsync(role, cancellationToken));

    public Task<string?> ResumeDownloadAsync(string role, CancellationToken cancellationToken) =>
        Do(() => controller.RuntimeResumeAsync(role, cancellationToken));

    public Task<string?> StopDownloadAsync(string role, CancellationToken cancellationToken) =>
        Do(() => controller.RuntimeStopAsync(role, cancellationToken));

    /// <summary>"Pause new work" for one of the three lengths of the menu.</summary>
    public Task<string?> PauseAsync(PauseChoice choice, CancellationToken cancellationToken) =>
        Do(() => choice switch
        {
            PauseChoice.OneHour => controller.PauseOneHourAsync(cancellationToken),
            PauseChoice.UntilTomorrow => controller.PauseUntilTomorrowAsync(cancellationToken),
            _ => controller.PauseUntilResumedAsync(cancellationToken),
        });

    public Task<string?> ResumeAsync(CancellationToken cancellationToken) =>
        Do(() => controller.ResumeAsync(cancellationToken));

    /// <summary>The line to show after a start of the service or a detach did not finish, in words.</summary>
    public static string? Describe(ElevatedResult result, string doing) => result.Outcome switch
    {
        ElevatedOutcome.Done => null,
        ElevatedOutcome.Cancelled => $"{doing} was cancelled. Nothing changed.",
        ElevatedOutcome.ProgramMissing => $"{doing} could not start: the connector's program was not found next to this window.",
        _ => $"{doing} did not finish (code {result.ExitCode}). See the connector's log, or run `occiplab-connector doctor`.",
    };

    /// <summary>
    /// Runs one action of the window under the activity tracker: ignored (null) while one with the same key is still running, otherwise the answer is the
    /// service's sentence or null. The work may be a pipe call or a longer chain (the elevated unpair, and later its server call): the activity lasts as long as it does.
    /// </summary>
    public async Task<ActivityOutcome?> RunAsync(ActivitySpec spec, Func<Task<string?>> work)
    {
        if (Activity.Begin(spec) is not { } action)
        {
            return null;
        }

        string? problem;
        try
        {
            problem = await work().ConfigureAwait(true);
        }
        catch
        {
            Activity.Complete(action, "The window could not finish that. See the window's log.");
            throw;
        }

        Activity.Complete(action, problem);
        return new ActivityOutcome(problem);
    }

    private static async Task<string?> Do(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (ServiceNotRunningException)
        {
            return ServiceDownProblem;
        }
        catch (PipeCallFailedException ex)
        {
            return ex.Message;
        }
    }
}

/// <summary>How an action run by <see cref="MainWindowPresenter.RunAsync"/> ended: the service's sentence when it was refused, null when it worked.</summary>
public sealed record ActivityOutcome(string? Problem);
