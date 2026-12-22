using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;

namespace OccipLab.Connector.Core.Tests;

public class BundleVerificationTests : IDisposable
{
    private readonly ECDsa _release = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-tests-" + Guid.NewGuid().ToString("N"));

    public BundleVerificationTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        _release.Dispose();
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    private static BundleManifest Manifest(Func<BundleManifest, BundleManifest>? change = null)
    {
        var manifest = new BundleManifest(
            "tracking", "1.2.0", "win-x64", "tracking_worker.main",
            [
                new BundleLayer("base", "base", new string('1', 64), 3_000_000_000),
                new BundleLayer("tracking", "role", new string('2', 64), 400_000_000),
                new BundleLayer("code", "code", new string('3', 64), 20_000_000),
            ],
            "12.8", "570.0", ["7.0", "8.6"], "0.1.0", ["tracking.run", "reanchor.run"]);
        return change is null ? manifest : change(manifest);
    }

    private (byte[] Bytes, byte[] Signature, string Digest) Sign(BundleManifest manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options);
        var signature = _release.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return (bytes, signature, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private ManifestVerifier Verifier(params ECDsa[] keys) =>
        new(keys.Length == 0 ? [_release.ExportSubjectPublicKeyInfo()] : keys.Select(k => k.ExportSubjectPublicKeyInfo()).ToArray());

    private static void Refuses(Action action, string fragment)
    {
        var error = Assert.Throws<BundleInvalidException>(action);
        Assert.Contains(fragment, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_correctly_signed_manifest_for_the_right_role_and_platform_is_accepted()
    {
        var (bytes, signature, digest) = Sign(Manifest());
        var manifest = Verifier().Verify(bytes, signature, digest, "tracking", "1.2.0", "win-x64");
        Assert.Equal("1.2.0", manifest.Version);
        Assert.Equal(3, manifest.Layers.Count);
        Assert.Contains("reanchor.run", manifest.Kinds);
    }

    [Fact]
    public void A_manifest_that_was_changed_after_signing_is_refused()
    {
        var (bytes, signature, digest) = Sign(Manifest());
        var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("1.2.0", "9.9.9", StringComparison.Ordinal));
        // The digest the assignment named no longer matches ...
        Refuses(() => Verifier().Verify(tampered, signature, digest, "tracking", "1.2.0", "win-x64"), "not the one the assignment named");
        // ... and even with the attacker's own digest, the signature does not cover the new bytes.
        var attackerDigest = Convert.ToHexStringLower(SHA256.HashData(tampered));
        Refuses(() => Verifier().Verify(tampered, signature, attackerDigest, "tracking", "1.2.0", "win-x64"), "signature");
    }

    [Fact]
    public void A_manifest_signed_by_a_key_the_connector_does_not_trust_is_refused()
    {
        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Manifest(), Json.Options);
        var signature = attacker.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Refuses(() => Verifier().Verify(bytes, signature, digest, "tracking", "1.2.0", "win-x64"), "signature");
    }

    [Fact]
    public void A_missing_empty_or_garbage_signature_is_refused()
    {
        var (bytes, _, digest) = Sign(Manifest());
        foreach (var bad in new[] { Array.Empty<byte>(), new byte[] { 1, 2, 3 }, new byte[64] })
        {
            Refuses(() => Verifier().Verify(bytes, bad, digest, "tracking", "1.2.0", "win-x64"), "signature");
        }
    }

    [Fact]
    public void Either_of_two_trusted_keys_is_accepted_so_a_key_can_be_rotated()
    {
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (bytes, signature, digest) = Sign(Manifest());
        Assert.Equal("1.2.0", Verifier(next, _release).Verify(bytes, signature, digest, "tracking", "1.2.0", "win-x64").Version);
    }

    [Fact]
    public void A_manifest_for_another_role_or_platform_or_an_older_version_is_refused()
    {
        var (bytes, signature, digest) = Sign(Manifest());
        Refuses(() => Verifier().Verify(bytes, signature, digest, "training", "1.2.0", "win-x64"), "another role");
        Refuses(() => Verifier().Verify(bytes, signature, digest, "tracking", "1.2.0", "linux-x64"), "another platform");
        Refuses(() => Verifier().Verify(bytes, signature, digest, "tracking", "1.3.0", "win-x64"), "older");
    }

    [Theory]
    [InlineData("..\\evil")]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("")]
    public void A_layer_with_an_unsafe_name_is_refused(string name)
    {
        var (bytes, signature, digest) = Sign(Manifest(m => m with { Layers = [.. m.Layers, new BundleLayer(name, "role", new string('4', 64), 10)] }));
        Refuses(() => Verifier().Verify(bytes, signature, digest, "tracking", "1.2.0", "win-x64"), "layer");
    }

    [Fact]
    public void Malformed_layers_are_refused()
    {
        var cases = new Func<BundleManifest, BundleManifest>[]
        {
            m => m with { Layers = [.. m.Layers, new BundleLayer("dup", "role", new string('4', 64), 10), new BundleLayer("DUP", "role", new string('5', 64), 10)] },
            m => m with { Layers = [.. m.Layers, new BundleLayer("x", "unknown-kind", new string('4', 64), 10)] },
            m => m with { Layers = [.. m.Layers, new BundleLayer("x", "role", "NOT-A-DIGEST", 10)] },
            m => m with { Layers = [.. m.Layers, new BundleLayer("x", "role", new string('4', 64), 0)] },
            m => m with { Layers = [.. m.Layers, new BundleLayer("second-code", "code", new string('4', 64), 10)] },
            m => m with { Layers = m.Layers.Where(l => l.Kind != LayerKinds.Code).ToList() },
            m => m with { Layers = [] },
        };
        foreach (var change in cases)
        {
            var (bytes, signature, digest) = Sign(Manifest(change));
            Assert.Throws<BundleInvalidException>(() => Verifier().Verify(bytes, signature, digest, "tracking", "1.2.0", "win-x64"));
        }
    }

    [Fact]
    public void A_manifest_that_is_not_json_or_far_too_large_is_refused()
    {
        var junk = Encoding.UTF8.GetBytes("not json at all");
        var signature = _release.SignData(junk, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Refuses(() => Verifier().Verify(junk, signature, Convert.ToHexStringLower(SHA256.HashData(junk)), "tracking", "1.2.0", "win-x64"), "cannot be read");
        var huge = new byte[300 * 1024];
        Refuses(() => Verifier().Verify(huge, signature, "0", "tracking", "1.2.0", "win-x64"), "size");
    }

    [Fact]
    public async Task A_layer_that_matches_its_digest_and_size_passes()
    {
        var path = Path.Combine(_folder, "layer");
        var content = Encoding.UTF8.GetBytes("the layer");
        await File.WriteAllBytesAsync(path, content);
        var layer = new BundleLayer("l", "role", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);
        await LayerVerifier.VerifyFileAsync(path, layer, CancellationToken.None);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task A_tampered_or_truncated_layer_is_refused_and_deleted()
    {
        var content = Encoding.UTF8.GetBytes("the layer");
        var layer = new BundleLayer("l", "role", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);

        var tampered = Path.Combine(_folder, "tampered");
        await File.WriteAllBytesAsync(tampered, Encoding.UTF8.GetBytes("the LAYER"));
        await Assert.ThrowsAsync<BundleInvalidException>(() => LayerVerifier.VerifyFileAsync(tampered, layer, CancellationToken.None));
        Assert.False(File.Exists(tampered));

        var truncated = Path.Combine(_folder, "truncated");
        await File.WriteAllBytesAsync(truncated, content.AsSpan(0, 4).ToArray());
        await Assert.ThrowsAsync<BundleInvalidException>(() => LayerVerifier.VerifyFileAsync(truncated, layer, CancellationToken.None));
        Assert.False(File.Exists(truncated));

        await Assert.ThrowsAsync<BundleInvalidException>(
            () => LayerVerifier.VerifyFileAsync(Path.Combine(_folder, "missing"), layer, CancellationToken.None));
    }

    [Theory]
    [InlineData("1.10.0", "1.9.0", 1)]
    [InlineData("1.2", "1.2.0", 0)]
    [InlineData("2.0.0", "10.0.0", -1)]
    [InlineData("abc", "0.0.1", -1)]
    public void Versions_compare_as_numbers_and_an_unparseable_one_is_older_than_any_minimum(string left, string right, int sign)
    {
        Assert.Equal(sign, Math.Sign(ManifestVersion.Compare(left, right)));
    }
}
