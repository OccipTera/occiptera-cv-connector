using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Config;

/// <summary>A setting the user asked for that this connector does not accept: the message is a plain sentence for the CLI.</summary>
public sealed class ConfigSettingException(string message) : Exception(message);

/// <summary>
/// <c>config set &lt;key&gt; &lt;value&gt;</c> (04 section 2): exactly the keys the command lists, each validated, with a plain-sentence
/// error. <c>gpu.allow</c> and <c>gpu.disabled</c> accept GPU indexes as well as UUIDs; indexes are resolved through the probe and stored as UUIDs, so the
/// setting keeps naming the right card whatever order nvidia-smi and CUDA number them in.
/// </summary>
public sealed class ConfigSetter(IConfigStore store, IGpuProbe probe)
{
    private static readonly string[] Keys =
    [
        "gpu.allow", "gpu.disabled", "gpu.minFreeVramMb", "workloads", "concurrency", "scratchDir", "cache.maxGb",
        "power.allowOnBattery", "proxy", "runtime", "webUrl",
    ];

    private readonly IConfigStore _store = store;
    private readonly IGpuProbe _probe = probe;

    public static IReadOnlyList<string> KnownKeys => Keys;

    public async Task SetAsync(string key, string value, CancellationToken cancellationToken)
    {
        var config = await _store.LoadAsync(cancellationToken);
        var updated = key switch
        {
            "gpu.allow" => config with { AllowedGpuUuids = await ParseGpuListAsync(key, value, cancellationToken) },
            "gpu.disabled" => config with { DisabledGpuUuids = await ParseGpuListAsync(key, value, cancellationToken) },
            "gpu.minFreeVramMb" => config with { MinFreeVramMb = ParseNonNegativeMb(key, value) },
            "workloads" => config with { Workloads = ParseKinds(key, value) },
            "concurrency" => config with { Concurrency = ParseConcurrency(value) },
            "scratchDir" => config with { ScratchDir = ParseScratchDir(value) },
            "cache.maxGb" => config with { CacheMaxGb = ParseCacheMaxGb(value) },
            "power.allowOnBattery" => config with { PowerAllowOnBattery = ParseBool(key, value) },
            "proxy" => config with { Proxy = string.IsNullOrWhiteSpace(value) ? null : value.Trim() },
            "runtime" => config with { Runtime = ParseRuntime(value) },
            "webUrl" => config with { WebUrl = ParseWebUrl(value) },
            _ => throw new ConfigSettingException($"the setting '{key}' is not known; the settings are: {string.Join(", ", Keys)}"),
        };
        await _store.SaveAsync(updated, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> ParseGpuListAsync(string key, string value, CancellationToken cancellationToken)
    {
        var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // 'none' (or nothing) clears the list; it is the way to turn every GPU back on.
        if (parts.Length == 0 || (parts.Length == 1 && string.Equals(parts[0], "none", StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }

        var gpus = await _probe.ProbeAsync(cancellationToken);
        var result = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (gpus.Any(g => string.Equals(g.Uuid, part, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(gpus.First(g => string.Equals(g.Uuid, part, StringComparison.OrdinalIgnoreCase)).Uuid);
            }
            else if (int.TryParse(part, out var index) && index >= 0 && index < gpus.Count)
            {
                result.Add(gpus[index].Uuid);
            }
            else
            {
                throw new ConfigSettingException(
                    $"the setting '{key}' names a GPU that is not on this machine: '{part}'; give a UUID or an index from 'nvidia-smi'");
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int ParseNonNegativeMb(string key, string value)
    {
        if (!int.TryParse(value, out var mb) || mb < 0)
        {
            throw new ConfigSettingException($"the setting '{key}' must be a whole number of megabytes, 0 or more");
        }

        return mb;
    }

    private static string[] ParseKinds(string key, string value)
    {
        var kinds = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var kind in kinds)
        {
            if (!kind.All(c => char.IsLetterOrDigit(c) || c is '.' or '_'))
            {
                throw new ConfigSettingException($"the setting '{key}' holds workload kinds like 'tracking.run'; '{kind}' is not one");
            }
        }

        return kinds.ToArray();
    }

    private static int ParseConcurrency(string value)
    {
        if (!int.TryParse(value, out var n) || n is < ConnectorConfig.MinConcurrency or > ConnectorConfig.MaxConcurrency)
        {
            throw new ConfigSettingException(
                $"the setting 'concurrency' must be a whole number between {ConnectorConfig.MinConcurrency} and {ConnectorConfig.MaxConcurrency}");
        }

        return n;
    }

    private static string ParseScratchDir(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ConfigSettingException("the setting 'scratchDir' must be a folder path");
        }

        return value.Trim();
    }

    private static int ParseCacheMaxGb(string value)
    {
        if (!int.TryParse(value, out var gb) || gb < 1)
        {
            throw new ConfigSettingException("the setting 'cache.maxGb' must be a whole number of gigabytes, 1 or more");
        }

        return gb;
    }

    private static bool ParseBool(string key, string value)
    {
        return value.ToLowerInvariant() switch
        {
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            _ => throw new ConfigSettingException($"the setting '{key}' must be true or false"),
        };
    }

    private static string ParseRuntime(string value)
    {
        var runtime = value.Trim().ToLowerInvariant();
        if (!ConnectorConfig.IsKnownRuntime(runtime))
        {
            throw new ConfigSettingException($"the setting 'runtime' must be '{ConnectorConfig.NativeRuntime}' or '{ConnectorConfig.DockerRuntime}'");
        }

        return runtime;
    }

    private static string? ParseWebUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null; // empty clears it
        }

        return WebAddress.OrNull(value)
            ?? throw new ConfigSettingException("webUrl must be a full https address, for example https://app.example.com");
    }
}
