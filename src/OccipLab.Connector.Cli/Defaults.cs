using System.Reflection;

namespace OccipLab.Connector.Cli;

/// <summary>
/// The values the command line uses in one place: the API address a machine pairs with, the name and the patience of the local
/// control pipe, and the shape of the connector's log file.
/// </summary>
public static class Defaults
{
    /// <summary>What a build keeps when it was not given an address: a host that never resolves, which pairing refuses.</summary>
    public const string PlaceholderApiBaseUrl = "https://api.cvfoundry.example";

    /// <summary>
    /// The API address this build was made for: build/publish.ps1 -ApiUrl writes it into the assembly (the <c>ConnectorApiUrl</c> build
    /// property), so it sits inside the signed program. A build made without it holds the placeholder.
    /// </summary>
    public static string ApiBaseUrl { get; } =
        typeof(Defaults).Assembly
            .GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "ConnectorApiUrl")?.Value is { Length: > 0 } baked
            ? baked
            : PlaceholderApiBaseUrl;

    /// <summary>True while <see cref="ApiBaseUrl"/> is still the placeholder, so pairing can refuse to use it silently.</summary>
    public static bool ApiBaseUrlIsPlaceholder => ApiUrlPolicy.IsPlaceholder(ApiBaseUrl);

    /// <summary>The local pipe between the service and the command line (04 section 2a).</summary>
    public const string PipeName = "OccipLabConnector";

    /// <summary>How long a command waits for the service's answer before it says the service is not running.</summary>
    public static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The log file under the log folder, and how it rolls: 10 MB, five files kept.</summary>
    public const string LogFileName = "connector.log";
    public const long MaxLogBytes = 10L * 1024 * 1024;
    public const int MaxLogFiles = 5;

    /// <summary>How often <c>logs --follow</c> looks for new lines.</summary>
    public static readonly TimeSpan FollowPoll = TimeSpan.FromMilliseconds(500);
}
