using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>
/// The runtime as the loop sees it: a test decides how many bundle tries fail and how the worker starts, and keeps the processes
/// it started so it can make them exit.
/// </summary>
public sealed class FakeRuntime : IWorkloadRuntime
{
    public IReadOnlyCollection<string> Roles { get; init; } = ["tracking", "training"];

    public List<(string Role, string Version)> EnsureCalls { get; } = [];

    public List<Assignment> Started { get; } = [];

    public List<FakeProcess> Processes { get; } = [];

    /// <summary>How many <c>EnsureBundleAsync</c> calls fail with a plain error before one succeeds (the download failures).</summary>
    public int BundleFailuresBeforeSuccess { get; set; }

    /// <summary>When set, every <c>EnsureBundleAsync</c> throws it: the bundle is invalid, and no number of tries helps.</summary>
    public BundleInvalidException? BundleInvalid { get; set; }

    public Exception? StartError { get; set; }

    /// <summary>When set, <c>EnsureBundleAsync</c> waits on it (or on the token) instead of answering: a download that never finishes.</summary>
    public Task? HangEnsure { get; set; }

    public async Task EnsureBundleAsync(string role, string version, IProgress<Preparing>? progress, CancellationToken cancellationToken)
    {
        EnsureCalls.Add((role, version));
        if (HangEnsure is not null)
        {
            // A download that only ends when the test ends it or the token fires.
            var winner = await Task.WhenAny(HangEnsure, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
            if (winner != HangEnsure)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (BundleInvalid is not null)
        {
            throw BundleInvalid;
        }

        if (EnsureCalls.Count <= BundleFailuresBeforeSuccess)
        {
            throw new IOException("the download dropped");
        }
    }

    public Task<IRunningProcess> StartAsync(Assignment assignment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Started.Add(assignment);
        if (StartError is not null)
        {
            throw StartError;
        }

        var process = new FakeProcess();
        Processes.Add(process);
        return Task.FromResult<IRunningProcess>(process);
    }
}
