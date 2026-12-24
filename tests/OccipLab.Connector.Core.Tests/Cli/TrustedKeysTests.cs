using System.Security.Cryptography;
using OccipLab.Connector.Cli.Host;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The trusted release keys (Q35): the embedded resource ships empty for now, the developer's file takes one base64 key per
/// line, and a malformed line is refused, not guessed at.
/// </summary>
public sealed class TrustedKeysTests : IDisposable
{
    private readonly string _folder;

    public TrustedKeysTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "occiplab-connector-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private static string KeyLine()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public void The_embedded_keys_hold_the_release_key_as_a_valid_p256_public_key()
    {
        var keys = TrustedKeys.FromEmbedded();
        Assert.Single(keys);
        using var ecdsa = System.Security.Cryptography.ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(keys[0], out _);
        Assert.Equal(256, ecdsa.KeySize);
    }

    [Fact]
    public void A_key_file_with_one_key_per_line_is_read()
    {
        var path = Path.Combine(_folder, "keys.txt");
        File.WriteAllText(path, $"{KeyLine()}\n{KeyLine()}\n");

        var keys = TrustedKeys.FromFile(path);

        Assert.Equal(2, keys.Count);
        // A key the parser read must be a key the verifier can import.
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(keys[0], out _);
    }

    [Fact]
    public void A_key_file_with_blank_lines_reads_the_keys_it_holds()
    {
        var path = Path.Combine(_folder, "keys.txt");
        File.WriteAllText(path, $"\n{KeyLine()}\n\n");

        Assert.Single(TrustedKeys.FromFile(path));
    }

    [Fact]
    public void A_malformed_line_is_refused()
    {
        var path = Path.Combine(_folder, "keys.txt");
        File.WriteAllText(path, "not-a-base64-key\n");

        Assert.Throws<OccipLab.Connector.Bundles.BundleInvalidException>(() => TrustedKeys.FromFile(path));
    }

    [Fact]
    public void A_missing_file_is_refused()
    {
        Assert.Throws<OccipLab.Connector.Bundles.BundleInvalidException>(() => TrustedKeys.FromFile(Path.Combine(_folder, "nope.txt")));
    }
}
