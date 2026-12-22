using System.Text.Json;
using System.Text.Json.Nodes;
using OccipLab.Connector.Api;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Config;

/// <summary>A config file the connector cannot read: missing keys are filled from the defaults, but a broken file is reported, not guessed at.</summary>
public sealed class ConfigStoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// <c>config.json</c> under <see cref="IPaths.Config"/> (04 section 7). Writes are atomic (a temp file, then a rename), so a crash
/// never leaves a half-written file; keys the connector does not know are preserved, so an upgrade or a hand edit never loses data.
/// A missing file gives the defaults. The credential is never written here.
/// </summary>
public sealed class JsonConfigStore(IPaths paths) : IConfigStore
{
    private static readonly string[] KnownKeys =
    [
        "apiBaseUrl", "machineName", "paused", "allowedGpuUuids", "minFreeVramMb", "workloads",
        "concurrency", "scratchDir", "cacheMaxGb", "powerAllowOnBattery", "proxy", "runtime", "webUrl",
    ];

    private readonly IPaths _paths = paths;

    private string FilePath => Path.Combine(_paths.Config, "config.json");

    public async Task<ConnectorConfig> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return ConnectorConfig.Default;
        }

        string text;
        try
        {
            text = await File.ReadAllTextAsync(FilePath, cancellationToken);
        }
        catch (IOException ex)
        {
            throw new ConfigStoreException("the config file could not be read", ex);
        }

        JsonNode? node;
        try
        {
            node = JsonSerializer.Deserialize<JsonNode>(text, Json.Options);
        }
        catch (JsonException ex)
        {
            throw new ConfigStoreException("the config file is not valid JSON", ex);
        }

        if (node is not JsonObject root)
        {
            throw new ConfigStoreException("the config file is not a JSON object");
        }

        var defaults = ConnectorConfig.Default;
        return new ConnectorConfig(
            ApiBaseUrl: StringProperty(root, "apiBaseUrl", defaults.ApiBaseUrl),
            MachineName: StringProperty(root, "machineName", defaults.MachineName),
            Paused: BooleanProperty(root, "paused", defaults.Paused),
            AllowedGpuUuids: StringListProperty(root, "allowedGpuUuids", defaults.AllowedGpuUuids),
            MinFreeVramMb: Int32Property(root, "minFreeVramMb", defaults.MinFreeVramMb),
            Workloads: StringListProperty(root, "workloads", defaults.Workloads),
            Concurrency: Int32Property(root, "concurrency", defaults.Concurrency),
            ScratchDir: StringProperty(root, "scratchDir", defaults.ScratchDir),
            CacheMaxGb: Int32Property(root, "cacheMaxGb", defaults.CacheMaxGb),
            PowerAllowOnBattery: BooleanProperty(root, "powerAllowOnBattery", defaults.PowerAllowOnBattery),
            Proxy: root["proxy"] is JsonNode proxy && proxy.GetValueKind() == JsonValueKind.String
                ? proxy.GetValue<string>()
                : defaults.Proxy,
            Runtime: StringProperty(root, "runtime", defaults.Runtime),
            WebUrl: WebAddress.OrNull(root["webUrl"] is JsonNode web && web.GetValueKind() == JsonValueKind.String ? web.GetValue<string>() : null))
        {
            DisabledGpuUuids = StringListProperty(root, "disabledGpuUuids", defaults.DisabledGpuUuids),
            PausedUntil = root["pausedUntil"] is JsonNode until && until.GetValueKind() == JsonValueKind.String
                && DateTimeOffset.TryParse(until.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed
                    : null,
        };
    }

    public async Task SaveAsync(ConnectorConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);

        // Start from what is on disk so unknown keys survive; replace the known ones.
        JsonObject root = new();
        if (File.Exists(FilePath))
        {
            try
            {
                var existing = await File.ReadAllTextAsync(FilePath, cancellationToken);
                var parsed = JsonSerializer.Deserialize<JsonNode>(existing, Json.Options);
                if (parsed is JsonObject existingObject)
                {
                    foreach (var (key, value) in existingObject)
                    {
                        if (value is not null)
                        {
                            root[key] = value.DeepClone();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A broken file is replaced by the settings being saved, not preserved.
            }
            catch (IOException)
            {
                // Same: if it cannot be read, it is overwritten.
            }
        }

        root["apiBaseUrl"] = config.ApiBaseUrl;
        root["machineName"] = config.MachineName;
        root["paused"] = config.Paused;
        root["allowedGpuUuids"] = new JsonArray(config.AllowedGpuUuids.Select(u => (JsonNode)u).ToArray());
        root["minFreeVramMb"] = config.MinFreeVramMb;
        root["workloads"] = new JsonArray(config.Workloads.Select(w => (JsonNode)w).ToArray());
        root["concurrency"] = config.Concurrency;
        root["scratchDir"] = config.ScratchDir;
        root["cacheMaxGb"] = config.CacheMaxGb;
        root["powerAllowOnBattery"] = config.PowerAllowOnBattery;
        root["proxy"] = config.Proxy;
        root["runtime"] = config.Runtime;
        root["webUrl"] = config.WebUrl;
        root["disabledGpuUuids"] = new JsonArray(config.DisabledGpuUuids.Select(u => (JsonNode)u).ToArray());
        root["pausedUntil"] = config.PausedUntil?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"config.json.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, root.ToJsonString(Json.Options), cancellationToken);
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static string StringProperty(JsonObject root, string key, string fallback) =>
        root[key] is JsonNode node && node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : fallback;

    private static bool BooleanProperty(JsonObject root, string key, bool fallback) =>
        root[key] is JsonNode node && node.GetValueKind() is JsonValueKind.True or JsonValueKind.False
            ? node.GetValue<bool>()
            : fallback;

    private static int Int32Property(JsonObject root, string key, int fallback) =>
        root[key] is JsonNode node && node.GetValueKind() == JsonValueKind.Number && int.TryParse(node.ToString(), out var value)
            ? value
            : fallback;

    private static IReadOnlyList<string> StringListProperty(JsonObject root, string key, IReadOnlyList<string> fallback)
    {
        if (root[key] is JsonArray array)
        {
            var values = new List<string>(array.Count);
            foreach (var element in array)
            {
                if (element is not null && element.GetValueKind() == JsonValueKind.String)
                {
                    values.Add(element.GetValue<string>());
                }
            }

            return values;
        }

        return fallback;
    }
}
