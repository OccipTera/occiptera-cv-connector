using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>The connector's folders, in a test's temp directory.</summary>
public sealed class FakePaths : IPaths
{
    public FakePaths(string root)
    {
        Data = root;
        Config = Path.Combine(root, "config");
        Logs = Path.Combine(root, "logs");
        Runs = Path.Combine(root, "runs");
        Layers = Path.Combine(root, "layers");
    }

    public string Data { get; }

    public string Config { get; }

    public string Logs { get; }

    public string Runs { get; }

    public string Layers { get; }

    public string RoleCache(string role) => Path.Combine(Data, "cache", role);

    public string RoleModels(string role) => Path.Combine(Data, "models", role);
}
