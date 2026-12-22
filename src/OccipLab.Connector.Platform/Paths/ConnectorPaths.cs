using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Paths;

/// <summary>
/// The folders the connector uses (04 section 5): Windows keeps everything under <c>%ProgramData%\OccipLabConnector</c>; Linux splits state, configuration and logs
/// the usual way. A role name becomes a folder name, so it is checked to be one.
/// </summary>
public sealed class ConnectorPaths : IPaths
{
    private readonly string _cache;
    private readonly string _models;

    public ConnectorPaths(string data, string config, string logs)
    {
        Data = data;
        Config = config;
        Logs = logs;
        Runs = Path.Combine(data, "runs");
        Layers = Path.Combine(data, "layers");
        _cache = Path.Combine(data, "cache");
        _models = Path.Combine(data, "models");
    }

    public string Data { get; }

    public string Config { get; }

    public string Logs { get; }

    public string Runs { get; }

    public string Layers { get; }

    public string RoleCache(string role) => Path.Combine(_cache, SafeRole(role));

    public string RoleModels(string role) => Path.Combine(_models, SafeRole(role));

    /// <summary>The folders for this operating system. <paramref name="programData"/> exists for tests.</summary>
    public static ConnectorPaths ForThisMachine(string? programData = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var root = Path.Combine(programData ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OccipLabConnector");
            return new ConnectorPaths(root, Path.Combine(root, "config"), Path.Combine(root, "logs"));
        }

        return new ConnectorPaths("/var/lib/occiplab-connector", "/etc/occiplab-connector", "/var/log/occiplab-connector");
    }

    private static string SafeRole(string role)
    {
        if (role.Length is 0 or > 32 || !char.IsAsciiLetterLower(role[0]) || role.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            throw new ArgumentException("a role is a short lowercase name", nameof(role));
        }

        return role;
    }
}
