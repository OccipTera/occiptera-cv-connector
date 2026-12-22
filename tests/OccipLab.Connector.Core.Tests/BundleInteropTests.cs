using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OccipLab.Connector.Bundles;

namespace OccipLab.Connector.Core.Tests;

/// <summary>
/// The connector reads what the shared builder (infrastructure repository, scripts/bundle) wrote: a real bundle made by it, with a throwaway key pair,
/// is in Fixtures/bundle. If the two ever disagree about the format (signature scheme, encryption, archive), these fail first.
/// </summary>
public sealed class BundleInteropTests : IDisposable
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bundle");
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-interop-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(Fixture, name));

    private static ManifestVerifier Verifier() => new([Convert.FromBase64String(File.ReadAllText(Path.Combine(Fixture, "public-key.b64")))]);

    private static BundleManifest Verify()
    {
        var manifest = Read("manifest.json");
        return Verifier().Verify(manifest, Read("manifest.sig"), Convert.ToHexStringLower(SHA256.HashData(manifest)), "tracking", "1.2.0", "win-x64");
    }

    [Fact]
    public void A_manifest_the_builder_signed_verifies_here_and_reads_as_the_builder_wrote_it()
    {
        var manifest = Verify();
        Assert.Equal("tracking_worker.main", manifest.EntryModule);
        Assert.Equal(["base", "tracking", "code"], manifest.Layers.Select(l => l.Name).ToArray());
        Assert.Equal(["base", "role", "code"], manifest.Layers.Select(l => l.Kind).ToArray());
        Assert.Equal("570.65", manifest.MinDriver);
        Assert.Equal("12.8", manifest.CudaVersion);
        Assert.Equal(["7.0", "8.6"], manifest.ComputeCapabilities.ToArray());
        Assert.Contains("compute.selftest", manifest.Kinds);
    }

    [Fact]
    public void The_same_manifest_with_one_byte_changed_is_refused()
    {
        var manifest = Read("manifest.json");
        manifest[manifest.Length / 2] ^= 1;
        Assert.Throws<BundleInvalidException>(() =>
            Verifier().Verify(manifest, Read("manifest.sig"), Convert.ToHexStringLower(SHA256.HashData(manifest)), "tracking", "1.2.0", "win-x64"));
    }

    [Fact]
    public async Task Every_layer_the_builder_stored_matches_its_digest_and_size_in_the_manifest()
    {
        var manifest = Verify();
        foreach (var layer in manifest.Layers)
        {
            var file = Path.Combine(Fixture, layer.Kind == LayerKinds.Code ? "code.fcl" : layer.Name + ".tar.gz");
            var copy = Path.Combine(_folder, layer.Name);
            Directory.CreateDirectory(_folder);
            File.Copy(file, copy);
            await LayerVerifier.VerifyFileAsync(copy, layer, CancellationToken.None);
        }
    }

    [Fact]
    public async Task The_builders_layers_unpack_to_what_it_archived()
    {
        await using (var stream = File.OpenRead(Path.Combine(Fixture, "base.tar.gz")))
        {
            await LayerExtractor.ExtractAsync(stream, Path.Combine(_folder, "base"), 1 << 20, CancellationToken.None);
        }

        Assert.Equal("fake interpreter", await File.ReadAllTextAsync(Path.Combine(_folder, "base", "python", "python.exe")));
        await using (var stream = File.OpenRead(Path.Combine(Fixture, "tracking.tar.gz")))
        {
            await LayerExtractor.ExtractAsync(stream, Path.Combine(_folder, "role"), 1 << 20, CancellationToken.None);
        }

        Assert.Equal("weights", await File.ReadAllTextAsync(Path.Combine(_folder, "role", "data", "checkpoints", "ckpt.pt")));
    }

    [Fact]
    public async Task The_code_layer_the_builder_encrypted_decrypts_here_and_unpacks_to_the_compiled_modules()
    {
        var key = CodeLayer.ParseKey(await File.ReadAllTextAsync(Path.Combine(Fixture, "code.key")));
        var plain = CodeLayer.Decrypt(Read("code.fcl"), key, "tracking", "1.2.0", "win-x64");
        using var stream = new MemoryStream(plain);
        await LayerExtractor.ExtractAsync(stream, Path.Combine(_folder, "code"), 1 << 20, CancellationToken.None);
        Assert.Equal("compiled worker code", await File.ReadAllTextAsync(Path.Combine(_folder, "code", "tracking_worker", "main.pyd")));
        Assert.True(File.Exists(Path.Combine(_folder, "code", "cvf_core", "worker.pyd")));
    }

    [Fact]
    public void The_code_layer_is_bound_to_its_role_version_platform_and_key_and_to_every_byte()
    {
        var key = CodeLayer.ParseKey(File.ReadAllText(Path.Combine(Fixture, "code.key")));
        var file = Read("code.fcl");
        foreach (var (role, version, platform) in new[] { ("training", "1.2.0", "win-x64"), ("tracking", "1.2.1", "win-x64"), ("tracking", "1.2.0", "linux-x64") })
        {
            Assert.Throws<BundleInvalidException>(() => CodeLayer.Decrypt(file, key, role, version, platform));
        }

        Assert.Throws<BundleInvalidException>(() => CodeLayer.Decrypt(file, RandomNumberGenerator.GetBytes(32), "tracking", "1.2.0", "win-x64"));
        var flipped = (byte[])file.Clone();
        flipped[^1] ^= 1;
        Assert.Throws<BundleInvalidException>(() => CodeLayer.Decrypt(flipped, key, "tracking", "1.2.0", "win-x64"));
        Assert.Throws<BundleInvalidException>(() => CodeLayer.Decrypt(file.AsSpan(0, 20), key, "tracking", "1.2.0", "win-x64"));
        var wrongMagic = (byte[])file.Clone();
        wrongMagic[0] = (byte)'X';
        Assert.Throws<BundleInvalidException>(() => CodeLayer.Decrypt(wrongMagic, key, "tracking", "1.2.0", "win-x64"));
        Assert.Throws<BundleInvalidException>(() => CodeLayer.Decrypt(file, key.AsSpan(0, 16), "tracking", "1.2.0", "win-x64"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("c2hvcnQ=")]
    public void A_code_key_that_is_not_32_bytes_of_base64_is_refused(string text)
    {
        Assert.Throws<BundleInvalidException>(() => CodeLayer.ParseKey(text));
    }

    // ----- the extractor against hostile archives -----

    private static MemoryStream Archive(Action<TarWriter> write)
    {
        var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            write(writer);
        }

        buffer.Position = 0;
        return buffer;
    }

    private static PaxTarEntry File_(string name, string content) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };

    private async Task Refuses(MemoryStream archive, string fragment)
    {
        var destination = Path.Combine(_folder, "dest-" + Guid.NewGuid().ToString("N")[..6]);
        var error = await Assert.ThrowsAsync<BundleInvalidException>(() => LayerExtractor.ExtractAsync(archive, destination, 1 << 20, CancellationToken.None));
        Assert.Contains(fragment, error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination), "a refused layer must not be left on disk");
    }

    [Fact]
    public async Task A_name_that_leaves_the_folder_is_refused_and_nothing_is_written_outside()
    {
        Directory.CreateDirectory(_folder);
        await Refuses(Archive(w => w.WriteEntry(File_("../escaped.txt", "x"))), "unsafe name");
        await Refuses(Archive(w => w.WriteEntry(File_("a/../../escaped.txt", "x"))), "unsafe name");
        await Refuses(Archive(w => w.WriteEntry(File_("/absolute.txt", "x"))), "unsafe name");
        await Refuses(Archive(w => w.WriteEntry(File_("C:/drive.txt", "x"))), "unsafe name");
        await Refuses(Archive(w => w.WriteEntry(File_("back\\slash.txt", "x"))), "unsafe name");
        Assert.False(File.Exists(Path.Combine(_folder, "escaped.txt")));
    }

    [Fact]
    public async Task Links_and_devices_are_refused()
    {
        await Refuses(Archive(w => w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "/etc/passwd" })), "not a file or a folder");
        await Refuses(Archive(w => w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "hard") { LinkName = "other" })), "not a file or a folder");
        await Refuses(Archive(w => w.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, "pipe"))), "not a file or a folder");
    }

    [Fact]
    public async Task The_same_name_twice_and_a_layer_that_unpacks_to_more_than_it_should_are_refused()
    {
        await Refuses(Archive(w =>
        {
            w.WriteEntry(File_("a.txt", "one"));
            w.WriteEntry(File_("A.TXT", "two"));
        }), "twice");

        var big = new string('x', 2000);
        var destination = Path.Combine(_folder, "limit");
        using var archive = Archive(w => w.WriteEntry(File_("big.txt", big)));
        var error = await Assert.ThrowsAsync<BundleInvalidException>(() => LayerExtractor.ExtractAsync(archive, destination, 1000, CancellationToken.None));
        Assert.Contains("more than it should", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Something_that_is_not_a_gzip_tar_is_refused_and_an_occupied_folder_is_never_unpacked_into()
    {
        await Refuses(new MemoryStream(Encoding.UTF8.GetBytes("this is not an archive at all")), "cannot be unpacked");
        var occupied = Path.Combine(_folder, "occupied");
        Directory.CreateDirectory(occupied);
        await File.WriteAllTextAsync(Path.Combine(occupied, "keep.txt"), "mine");
        using var archive = Archive(w => w.WriteEntry(File_("a.txt", "x")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LayerExtractor.ExtractAsync(archive, occupied, 1 << 20, CancellationToken.None));
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(occupied, "keep.txt")));
    }

    [Fact]
    public void An_entry_module_that_is_an_option_or_a_path_is_refused()
    {
        // The worker is started as python -c "import {entryModule} as m; m.main()": nothing but a dotted module name may be there.
        foreach (var bad in new[] { "-c", "--version", "a/b", "tracking worker", "a..b", "", "1abc" })
        {
            var manifest = new BundleManifest(
                "tracking", "1.2.0", "win-x64", bad, [new BundleLayer("code", "code", new string('3', 64), 10)], "12.8", "570.65", ["7.0"], "0.1.0", ["tracking.run"]);
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest, OccipLab.Connector.Api.Json.Options);
            var signature = ecdsa.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            var verifier = new ManifestVerifier([ecdsa.ExportSubjectPublicKeyInfo()]);
            Assert.Throws<BundleInvalidException>(() =>
                verifier.Verify(bytes, signature, Convert.ToHexStringLower(SHA256.HashData(bytes)), "tracking", "1.2.0", "win-x64"));
        }
    }
}
