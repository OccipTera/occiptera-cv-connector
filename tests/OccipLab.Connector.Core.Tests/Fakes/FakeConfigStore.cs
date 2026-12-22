using OccipLab.Connector.Config;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>The config in memory: a test pauses the loop or changes a setting the way <c>config set</c> would.</summary>
public sealed class FakeConfigStore : IConfigStore
{
    public ConnectorConfig Config { get; set; } = ConnectorConfig.Default;

    public int LoadCount { get; private set; }

    public int SaveCount { get; private set; }

    public Task<ConnectorConfig> LoadAsync(CancellationToken cancellationToken)
    {
        LoadCount++;
        return Task.FromResult(Config);
    }

    public Task SaveAsync(ConnectorConfig config, CancellationToken cancellationToken)
    {
        SaveCount++;
        Config = config;
        return Task.CompletedTask;
    }
}
