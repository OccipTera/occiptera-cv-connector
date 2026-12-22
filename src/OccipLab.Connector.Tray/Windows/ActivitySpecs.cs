using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray.Flyout;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>The words of every action the window sends (design 25 section 13). One place, so the bell, the popup, the button labels and the tests agree.</summary>
internal static class ActivitySpecs
{
    private const string Short = "This usually takes a few seconds.";
    private const string KeepRunning = "Jobs that are already running keep going.";

    public const string PauseKey = "pause";
    public const string ResumeKey = "resume";
    public const string DetachKey = "detach";

    public static ActivitySpec Pause(PauseChoice choice) => new(
        PauseKey, "Pausing new work...", KeepRunning, Short, "Paused new work",
        choice switch
        {
            PauseChoice.OneHour => $"No new work for the next hour. {KeepRunning}",
            PauseChoice.UntilTomorrow => $"No new work until tomorrow. {KeepRunning}",
            _ => $"No new work until you resume. {KeepRunning}",
        },
        "Could not pause new work");

    public static ActivitySpec Resume() => new(
        ResumeKey, "Resuming work...", "The connector is asking the service to take jobs again.", Short,
        "Resumed work", "This computer takes new jobs again.", "Could not resume work");

    public static ActivitySpec Detach() => new(
        DetachKey, "Detaching this computer...", "Confirm the Windows administrator prompt if it appears.", "Do not close the connector until this finishes.",
        "Detached this computer", "It no longer takes OccipLab jobs. Pair it again to use it.", "Could not detach this computer");

    public static ActivitySpec Gpu(string uuid, bool enabled) => new(
        $"gpu:{uuid}", enabled ? "Turning the GPU on..." : "Turning the GPU off...", "The connector is telling the service.", Short,
        enabled ? "Turned the GPU on" : "Turned the GPU off", enabled ? "New jobs can use it again." : KeepRunning, enabled ? "Could not turn the GPU on" : "Could not turn the GPU off");

    public static ActivitySpec StopJob(string attemptId, bool force) => new(
        $"stop:{attemptId}", force ? "Ending the job..." : "Stopping the job...", "The connector is asking the service to stop it.", Short,
        force ? "Ended the job" : "Stopped the job", "It no longer runs on this computer.", force ? "Could not end the job" : "Could not stop the job");

    public static ActivitySpec DownloadAll() => new(
        "download:all", "Starting downloads...", "The connector is asking the service to fetch the runtimes.", Short,
        "Started the downloads", "Their progress is in Downloads.", "Could not start the downloads");

    public static ActivitySpec Download(string role, string verb) => verb switch
    {
        "pause" => Make(role, "pause", "Pausing the download...", "Paused the download", "Could not pause the download"),
        "resume" => Make(role, "resume", "Resuming the download...", "Resumed the download", "Could not resume the download"),
        "stop" => Make(role, "stop", "Stopping the download...", "Stopped the download", "Could not stop the download"),
        _ => Make(role, "start", "Starting the download...", "Started the download", "Could not start the download"),
    };

    private static ActivitySpec Make(string role, string verb, string running, string done, string failed) => new(
        $"download:{role}:{verb}", running, "The connector is asking the service.", Short, done, "Its progress is in Downloads.", failed);
}
