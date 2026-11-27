namespace FoundryConnector.Cli;

/// <summary>
/// The values the command line uses in one place: the API address a machine pairs with, the name and the patience of the local
/// control pipe, and the shape of the connector's log file.
/// </summary>
public static class Defaults
{
    // TODO: the real address is not decided yet; pairing refuses this placeholder until it is (the user must give --api).
    public const string ApiBaseUrl = "https://api.cvfoundry.example";

    /// <summary>True while <see cref="ApiBaseUrl"/> is still the placeholder, so pairing can refuse to use it silently.</summary>
    public static bool ApiBaseUrlIsPlaceholder => ApiBaseUrl.EndsWith(".example", StringComparison.Ordinal);

    /// <summary>The local pipe between the service and the command line (04 section 2a).</summary>
    public const string PipeName = "FoundryConnector";

    /// <summary>How long a command waits for the service's answer before it says the service is not running.</summary>
    public static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The log file under the log folder, and how it rolls: 10 MB, five files kept.</summary>
    public const string LogFileName = "connector.log";
    public const long MaxLogBytes = 10L * 1024 * 1024;
    public const int MaxLogFiles = 5;

    /// <summary>How often <c>logs --follow</c> looks for new lines.</summary>
    public static readonly TimeSpan FollowPoll = TimeSpan.FromMilliseconds(500);
}
