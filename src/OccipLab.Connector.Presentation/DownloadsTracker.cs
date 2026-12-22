using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Presentation;

/// <summary>
/// Remembers, for this run of the window, the runtimes that finished downloading while it was open, so the downloads popup can list
/// them as Ready until "Clear finished". A runtime that was in flight and is now Ready is finished; one that was never seen in flight
/// (it was there all along) is not. Pure: a status goes in, the finished list comes out.
/// </summary>
public sealed class DownloadsTracker
{
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private readonly List<RuntimeStatus> _finished = [];

    /// <summary>The runtimes that finished in this session, oldest first.</summary>
    public IReadOnlyList<RuntimeStatus> Finished => _finished;

    /// <summary>Takes the next status. Does nothing for a status without runtimes (a service that does not send them yet).</summary>
    public void Observe(StatusDto status)
    {
        foreach (var runtime in status.Runtimes ?? [])
        {
            switch (runtime.Phase)
            {
                case RuntimePhase.Queued or RuntimePhase.Downloading or RuntimePhase.Paused or RuntimePhase.Verifying or RuntimePhase.Updating:
                    _inFlight.Add(runtime.Role);
                    _finished.RemoveAll(f => f.Role == runtime.Role);
                    break;

                case RuntimePhase.Ready when _inFlight.Remove(runtime.Role):
                    _finished.RemoveAll(f => f.Role == runtime.Role);
                    _finished.Add(runtime);
                    break;

                case RuntimePhase.Missing:
                    // Stopped, or deleted: it is no longer in flight and did not finish.
                    _inFlight.Remove(runtime.Role);
                    break;
            }
        }
    }

    /// <summary>"Clear finished".</summary>
    public void Clear() => _finished.Clear();
}
