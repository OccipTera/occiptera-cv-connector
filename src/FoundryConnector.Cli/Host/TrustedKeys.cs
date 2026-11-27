using System.Reflection;
using System.Text.Json;
using FoundryConnector.Bundles;

namespace FoundryConnector.Cli.Host;

/// <summary>
/// The release public keys the connector trusts for bundle signatures (Q35). They ship in the embedded resource
/// <c>Host/trusted-keys.json</c>, empty for now: the release key is created later by the owner. With no key the connector starts,
/// but every bundle verification fails with a clear log line and <c>doctor</c> reports it. A developer's own key comes from a file,
/// one base64 key per line, and is only accepted with <c>--dev</c>.
/// </summary>
public static class TrustedKeys
{
    private const string EmbeddedResourceName = "FoundryConnector.Cli.Host.trusted-keys.json";

    /// <summary>The keys built into this connector; an empty list means "no release key is built in yet".</summary>
    public static IReadOnlyList<byte[]> FromEmbedded()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new BundleInvalidException("the trusted keys are missing from the connector itself");
        using var reader = new StreamReader(stream);
        return ParseEmbedded(reader.ReadToEnd());
    }

    /// <summary>The developer's key file: one base64 key per line, blank lines ignored, anything else refused.</summary>
    public static IReadOnlyList<byte[]> FromFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new BundleInvalidException($"the key file {path} does not exist");
        }

        var keys = new List<byte[]>();
        foreach (var rawLine in File.ReadAllText(path).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!IsBase64(line) || line.Length < 16)
            {
                throw new BundleInvalidException("a line of the key file is not a base64 key");
            }

            keys.Add(Convert.FromBase64String(line));
        }

        return keys;
    }

    private static List<byte[]> ParseEmbedded(string text)
    {
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            throw new BundleInvalidException("the trusted keys built into the connector cannot be read");
        }

        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("keys", out var keys) is false
            || keys.ValueKind != JsonValueKind.Array)
        {
            throw new BundleInvalidException("the trusted keys built into the connector are not a list");
        }

        var result = new List<byte[]>();
        foreach (var element in keys.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || !IsBase64(element.GetString()!))
            {
                throw new BundleInvalidException("a built-in trusted key is not base64");
            }

            result.Add(Convert.FromBase64String(element.GetString()!));
        }

        return result;
    }

    private static bool IsBase64(string text)
    {
        try
        {
            Convert.FromBase64String(text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
