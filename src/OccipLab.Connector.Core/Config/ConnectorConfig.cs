namespace OccipLab.Connector.Config;

/// <summary>
/// The connector's non-secret settings (04 section 7), kept in <c>config.json</c> under the data folder.
/// The credential is never here: it lives only in the secret store, and a run token or a bundle key never touches disk.
/// </summary>
public sealed record ConnectorConfig(
    string ApiBaseUrl,
    string MachineName,
    bool Paused,
    IReadOnlyList<string> AllowedGpuUuids,
    int MinFreeVramMb,
    IReadOnlyList<string> Workloads,
    int Concurrency,
    string ScratchDir,
    int CacheMaxGb,
    bool PowerAllowOnBattery,
    string? Proxy,
    string Runtime,
    string? WebUrl = null)
{
    /// <summary>GPUs the user turned off (UUIDs): never offered, whatever <see cref="AllowedGpuUuids"/> says. An older connector ignores the key.</summary>
    public IReadOnlyList<string> DisabledGpuUuids { get; init; } = [];

    /// <summary>When a pause ends by itself; null with <see cref="Paused"/> set means until resumed.</summary>
    public DateTimeOffset? PausedUntil { get; init; }

    /// <summary>Is the machine paused at <paramref name="now"/>? A pause with an end that has passed is over.</summary>
    public bool IsPausedAt(DateTimeOffset now) => Paused && (PausedUntil is null || now < PausedUntil);

    public bool IsGpuDisabled(string uuid) =>
        DisabledGpuUuids.Any(d => string.Equals(d, uuid, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The defaults a missing file gives (04 section 2): no GPUs excluded, no workloads excluded, one run at a time,
    /// 50 GB of cache, no battery work, the native runtime. <see cref="MinFreeVramMb"/> of 0 means "the workload minimum
    /// plus 1 GB", which the work loop decides.
    /// </summary>
    public static ConnectorConfig Default { get; } = new(
        ApiBaseUrl: string.Empty,
        MachineName: string.Empty,
        Paused: false,
        AllowedGpuUuids: [],
        MinFreeVramMb: 0,
        Workloads: [],
        Concurrency: 1,
        ScratchDir: string.Empty,
        CacheMaxGb: 50,
        PowerAllowOnBattery: false,
        Proxy: null,
        Runtime: "native");

    public const int MinConcurrency = 1;
    public const int MaxConcurrency = 8;
    public const string NativeRuntime = "native";
    public const string DockerRuntime = "docker";

    public static bool IsKnownRuntime(string runtime) =>
        runtime is NativeRuntime or DockerRuntime;
}
