using OccipLab.Connector.Api;

namespace OccipLab.Connector.Cli.Host;

/// <summary>
/// The API as a bundle source (Q35): the connector API answers the bundle route, but its class does not declare
/// <see cref="IBundleSource"/> (a gap for the lead), so the host adapts it in one line.
/// </summary>
public sealed class ApiBundleSource(IConnectorApi api) : IBundleSource
{
    public Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken) =>
        api.GetBundleAsync(role, platform, cancellationToken);
}
