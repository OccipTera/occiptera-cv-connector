using OccipLab.Connector.Security;

namespace OccipLab.Connector.Api;

// The wire models of the connector API (design 02; repos/occiptera-cv-api, occiplab_api/api/connector/schemas.py). JSON is camelCase.
// A secret value is a Secret, so printing or logging one of these records never shows it.

public sealed record MachineInfo(string Name, string Os, string OsVersion, string Arch, string ConnectorVersion);

public sealed record PairRequest(string Code, MachineInfo Machine);

public sealed record PairResponse(string ConnectorId, string PoolId, Secret Credential, string ApiBaseUrl, string? WebUrl = null);

/// <summary>One GPU as the machine reports it. <see cref="Disabled"/> is set (and written) only when the user turned the GPU off in the window or with <c>gpu.disabled</c>.</summary>
public sealed record GpuInfo(
    int Index, string Uuid, string Name, int VramMb, int FreeVramMb, string ComputeCapability, string Driver, bool? Disabled = null);

public sealed record RunningRun(string JobId, string AttemptId, string ContainerState);

public sealed record Preparing(string Role, string Version, int DoneMb, int TotalMb);

public sealed record Capabilities(
    IReadOnlyList<GpuInfo> Gpus, string Platform, int DiskFreeGb, int MaxConcurrentRuns, IReadOnlyList<string> Workloads);

public sealed record HeartbeatRequest(
    string ConnectorVersion, string Status, IReadOnlyList<RunningRun> Running, Preparing? Preparing, Capabilities Capabilities);

/// <summary>One run this connector holds, as the heartbeat answer names it: the job's name and how far it is, for the window. All but the attempt id and kind may be absent.</summary>
public sealed record RunInfo(
    string AttemptId, string Kind, string? JobName = null, double? Percent = null, string? Stage = null, int? CurrentFrame = null,
    int? TotalFrames = null);

public sealed record HeartbeatResponse(
    string MinConnectorVersion, int PollSeconds, int HeartbeatSeconds, bool Revoked, string? Message,
    IReadOnlyList<string> Kinds, IReadOnlyDictionary<string, string> Bundles, IReadOnlyList<RunInfo>? Runs = null);

public sealed record FreeGpu(string Uuid, int FreeVramMb);

public sealed record OfferRequest(
    IReadOnlyList<FreeGpu> FreeGpus, int FreeRamMb, int FreeDiskGb, int FreeSlots, IReadOnlyList<string> Roles,
    IReadOnlyList<string> Kinds);

public sealed record RuntimeSpec(string Type, string Role, string Version, string ManifestSha256, Secret BundleKey);

public sealed record RunLimits(int MaxRuntimeMinutes, int RamMb, int ScratchGb);

public sealed record Assignment(
    string JobId, string AttemptId, string Kind, RuntimeSpec Runtime, IReadOnlyList<string> GpuUuids, RunLimits Limits,
    IReadOnlyDictionary<string, string> Env, Secret RunToken, int ScratchGb, int? CancelGraceSeconds);

public sealed record ReleaseRequest(string Reason);

public sealed record StoppedRequest(int ExitCode, string Reason, string LogTail);

/// <summary>Why a claimed run goes back in line without having started (02 section 5).</summary>
public static class ReleaseReasons
{
    public const string BundleDownloadFailed = "bundle_download_failed";
    public const string BundleInvalid = "bundle_invalid";
    public const string RuntimeUnavailable = "runtime_unavailable";
    public const string GpuUnavailable = "gpu_unavailable";
    public const string DiskFull = "disk_full";
    public const string ConnectorShutdown = "connector_shutdown";
}

/// <summary>Why a started worker stopped without reporting (02 section 5).</summary>
public static class StopReasons
{
    public const string Cancelled = "cancelled";
    public const string UserStopped = "user_stopped";
    public const string Crashed = "crashed";
    public const string Oom = "oom";
    public const string Timeout = "timeout";
    public const string DiskLimit = "disk_limit";
}
