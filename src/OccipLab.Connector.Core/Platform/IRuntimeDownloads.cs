using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Platform;

/// <summary>
/// The service's view of the runtimes (a role at a version) this machine needs: which are here, which are missing, and the one download that runs
/// at a time (design 25 sections 3, 4.4 and 4.6). The work loop's own download of a runtime goes through it, so a job's download is visible and shared.
/// Plain .NET types only: the Linux service and a later Linux window use the same contract.
/// <para>
/// A refusal that is about the person's request (an unknown runtime, a job waiting, too little disk space) is a <see cref="ControlRefusedException"/>
/// with a sentence to show; everything else is a failure of the download itself and shows as the runtime's <see cref="RuntimeStatus.Problem"/>.
/// </para>
/// </summary>
public interface IRuntimeDownloads
{
    /// <summary>One entry per runtime the server expects, ordered by role. Never holds a link, a key or a path.</summary>
    IReadOnlyList<RuntimeStatus> GetStatuses();

    /// <summary>What a download in progress has fetched, in megabytes, for the heartbeat and the status; null when nothing is downloading.</summary>
    PreparingStatus? GetActivePreparing();

    /// <summary>The heartbeat of the role the loop is preparing: its done and total megabytes, or null when that role is not downloading.</summary>
    PreparingStatus? GetProgress(string role);

    /// <summary>
    /// The versions the heartbeat answer says the server expects (role to version). A role seen for the first time, or at a new version, is checked
    /// in the background; a newer version of a runtime that was here is queued as an update. Never throws and never waits.
    /// </summary>
    void Expect(IReadOnlyDictionary<string, string> bundles);

    /// <summary>Checks the runtimes again when the last check is older than five minutes. Never throws and never waits.</summary>
    void RefreshIfStale();

    /// <summary>Starts, or queues behind the running one, the download of a role's runtime.</summary>
    Task DownloadAsync(string role, CancellationToken cancellationToken);

    /// <summary>Pauses a role's download and keeps what it fetched. Refused while a job waits for it.</summary>
    Task PauseAsync(string role, CancellationToken cancellationToken);

    /// <summary>Continues a paused (or failed) download from its checkpoint.</summary>
    Task ResumeAsync(string role, CancellationToken cancellationToken);

    /// <summary>Stops a role's download and deletes what it had fetched, except what another download still needs. Ends the runs waiting for it.</summary>
    Task StopAsync(string role, CancellationToken cancellationToken);

    /// <summary>
    /// Makes a role's runtime present for a job: joins the role's download, resumes it when paused or queues it when missing, and marks the job as waiting
    /// (<paramref name="jobKind"/> is the kind word shown to the person). Returns when the runtime is present and verified; throws what the download threw.
    /// </summary>
    Task EnsureForRunAsync(string role, string version, string attemptId, string? jobKind, CancellationToken cancellationToken);
}
