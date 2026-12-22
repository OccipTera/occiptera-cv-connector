using System.Text.Json.Serialization;

namespace OccipLab.Connector.Bundles;

/// <summary>One content-addressed layer of a bundle. A layer is kept once by its digest, whatever bundle or role listed it (04 section 6).</summary>
public sealed record BundleLayer(string Name, string Kind, string Sha256, long SizeBytes);

/// <summary>
/// The signed manifest of a runtime bundle (04 section 6): what it holds, what it needs, and which workloads it carries. It is parsed only
/// after its signature has been verified (<see cref="ManifestVerifier"/>); nothing in it is trusted before that.
/// </summary>
public sealed record BundleManifest(
    string Role,
    string Version,
    string Platform,
    string EntryModule,
    IReadOnlyList<BundleLayer> Layers,
    [property: JsonPropertyName("cudaVersion")] string CudaVersion,
    string MinDriver,
    IReadOnlyList<string> ComputeCapabilities,
    string MinConnectorVersion,
    IReadOnlyList<string> Kinds);

/// <summary>The layer kinds the connector knows how to unpack.</summary>
public static class LayerKinds
{
    public const string Base = "base";
    public const string Role = "role";
    public const string Code = "code";

    public static bool IsKnown(string kind) => kind is Base or Role or Code;
}

/// <summary>Dotted version numbers, compared part by part as numbers ("1.10.0" is newer than "1.9.0").</summary>
public static class ManifestVersion
{
    public static int Compare(string left, string right)
    {
        var a = Parse(left);
        var b = Parse(right);
        var width = Math.Max(a.Length, b.Length);
        for (var i = 0; i < width; i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y)
            {
                return x.CompareTo(y);
            }
        }

        return 0;
    }

    private static long[] Parse(string version)
    {
        var parts = version.Split('.');
        var numbers = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
            {
                // Not a number: older than anything real, so an unparseable version can never satisfy a minimum.
                return [-1];
            }
        }

        return numbers;
    }
}
