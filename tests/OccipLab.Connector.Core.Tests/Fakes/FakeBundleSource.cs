using OccipLab.Connector.Api;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>
/// The bundle route as the runtime sees it: the test decides what the server lists, and every ask is recorded so a test can
/// count how many times the route was called (a link renewal is one of those calls).
/// </summary>
public sealed class FakeBundleSource : IBundleSource
{
    public List<(string Role, string Platform)> Requests { get; } = [];

    /// <summary>The links the route answers with; null means "no bundle is published" (HTTP 404).</summary>
    public BundleLinks? Links { get; set; }

    public Exception? Error { get; set; }

    public Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken)
    {
        Requests.Add((role, platform));
        if (Error is not null)
        {
            throw Error;
        }

        return Task.FromResult(Links);
    }
}
