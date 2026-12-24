namespace OccipLab.Connector.Config;

/// <summary>
/// Where <see cref="ConnectorConfig"/> is kept. The store never holds the credential: that belongs to the secret store only.
/// </summary>
public interface IConfigStore
{
    Task<ConnectorConfig> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(ConnectorConfig config, CancellationToken cancellationToken);
}
