using System.Net;
using System.Security.Cryptography;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Runtime.Native;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// The native runtime end to end over the real fixture bundle (Fixtures/bundle, made by the shared builder): the blob host serves
/// the fixture files, the sandbox records what it is asked to start, and a temp folder plays the machine's data folder.
/// </summary>
public sealed class NativeRuntimeEndToEndTests : IDisposable
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bundle");

    private readonly string _data = Path.Combine(Path.GetTempPath(), "fc-native-" + Guid.NewGuid().ToString("N"));
    private readonly FakePaths _paths;
    private readonly FakeBundleSource _source = new();
    private readonly BlobHandler _blob = new();
    private readonly RecordingSandbox _sandbox = new();
    private readonly NativeWorkloadRuntime _runtime;

    public NativeRuntimeEndToEndTests()
    {
        _paths = new FakePaths(_data);
        Directory.CreateDirectory(_data);
        _blob.Files["/manifest.json"] = File.ReadAllBytes(Path.Combine(Fixture, "manifest.json"));
        _blob.Files["/manifest.sig"] = File.ReadAllBytes(Path.Combine(Fixture, "manifest.sig"));
        _blob.Files["/base.tar.gz"] = File.ReadAllBytes(Path.Combine(Fixture, "base.tar.gz"));
        _blob.Files["/tracking.tar.gz"] = File.ReadAllBytes(Path.Combine(Fixture, "tracking.tar.gz"));
        _blob.Files["/code.fcl"] = File.ReadAllBytes(Path.Combine(Fixture, "code.fcl"));
        _source.Links = Links();
        _runtime = new NativeWorkloadRuntime(
            _source, new HttpClient(_blob),
            [Convert.FromBase64String(File.ReadAllText(Path.Combine(Fixture, "public-key.b64")))],
            _paths, _sandbox, "win-x64", ["tracking"]);
    }

    public void Dispose()
    {
        _blob.Dispose();
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private static BundleLinks Links()
    {
        var manifest = File.ReadAllBytes(Path.Combine(Fixture, "manifest.json"));
        var layers = new List<BundleLayerLink>();
        foreach (var (name, file) in new[] { ("base", "base.tar.gz"), ("tracking", "tracking.tar.gz"), ("code", "code.fcl") })
        {
            var bytes = File.ReadAllBytes(Path.Combine(Fixture, file));
            layers.Add(new BundleLayerLink(name, name == "code" ? "code" : name == "base" ? "base" : "role",
                Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, $"https://blob.example.com/{file}?sig=one"));
        }

        return new BundleLinks(
            "tracking", "1.2.0", "win-x64", Convert.ToHexStringLower(SHA256.HashData(manifest)),
            new SignedLink("https://blob.example.com/manifest.json?sig=one"),
            new SignedLink("https://blob.example.com/manifest.sig?sig=one"),
            layers, DateTimeOffset.UtcNow.AddMinutes(30));
    }

    private static Assignment Assignment(string bundleKey) => new(
        "1001", "01J1ATTEMPT", "tracking.run",
        new RuntimeSpec("native", "tracking", "1.2.0", "aa", new Secret(bundleKey)),
        ["GPU-1"], new RunLimits(60, 4096, 10),
        new Dictionary<string, string>(), new Secret("run-token-value"), 10, 30);

    [Fact]
    public async Task EnsureBundle_downloads_verifies_and_unpacks_the_layers_once_and_a_second_call_downloads_nothing()
    {
        await _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None);

        // The base and role layers are unpacked once, by digest; the code layer is verified only, never unpacked.
        Assert.True(File.Exists(Path.Combine(_paths.Layers, "5c9863f229e7", "python", "python.exe")));
        Assert.True(File.Exists(Path.Combine(_paths.Layers, "8c16181f78c7", "data", "checkpoints", "ckpt.pt")));
        var code = File.ReadAllBytes(Path.Combine(Fixture, "code.fcl"));
        Assert.Equal(code, File.ReadAllBytes(Path.Combine(_paths.Layers, "0efa0ad3f48a480a52601ad5201741cb2acfddd08eeda17d692785aa563e619a.fcl")));
        // An unpacked layer's folder is named by 12 characters of its digest, with the whole digest in a marker (Windows path lengths).
        Assert.Equal("5c9863f229e7a1dbf920bdb6d2b6d42eb2ec4efb001d4e7658f7dd15e8c609d2",
            File.ReadAllText(Path.Combine(_paths.Layers, "5c9863f229e7", ".layer-sha256")));
        AssertX.NoFiles(_paths.Layers, "*.part");
        AssertX.NoDirectories(_paths.Layers, "*.tmp");

        var requestsAfterFirst = _blob.Requests.Count;
        await _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None);
        // A second ensure of the same version downloads nothing.
        Assert.Equal(requestsAfterFirst, _blob.Requests.Count);
    }

    [Fact]
    public async Task A_retry_of_the_same_attempt_starts_again_over_the_folder_the_first_start_left()
    {
        await _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None);
        var key = await File.ReadAllTextAsync(Path.Combine(Fixture, "code.key"));

        // The first start crashes and its folder is left behind (the process was not disposed).
        await _runtime.StartAsync(Assignment(key), CancellationToken.None);
        var second = await _runtime.StartAsync(Assignment(key), CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_paths.Runs, "01J1ATTEMPT", "code")));
        await second.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_builds_the_worker_from_the_verified_bundle_and_dispose_deletes_the_run_folder()
    {
        await _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None);
        var key = await File.ReadAllTextAsync(Path.Combine(Fixture, "code.key"));

        var process = await _runtime.StartAsync(Assignment(key), CancellationToken.None);
        var spec = _sandbox.Specs.Single();

        // The executable is the interpreter inside the unpacked base layer.
        Assert.EndsWith(Path.Combine("python", "python.exe"), spec.Executable);
        Assert.StartsWith(_paths.Layers, spec.Executable);
        // The code folder on PYTHONPATH holds the decrypted compiled modules.
        var codeFolder = spec.Environment["PYTHONPATH"].Split(';')[0];
        Assert.Equal(Path.Combine(_paths.Runs, "01J1ATTEMPT", "code"), codeFolder);
        Assert.Equal("compiled worker code", await File.ReadAllTextAsync(Path.Combine(codeFolder, "tracking_worker", "main.pyd")));
        Assert.Contains("-c", spec.Arguments);
        Assert.Contains("import tracking_worker.main as m; m.main()", spec.Arguments);

        await process.DisposeAsync();
        Assert.False(Directory.Exists(Path.Combine(_paths.Runs, "01J1ATTEMPT")), "disposing the process deletes the run folder");
    }

    [Fact]
    public async Task A_tampered_manifest_is_refused_and_leaves_no_unpacked_folder_behind()
    {
        var tampered = (byte[])File.ReadAllBytes(Path.Combine(Fixture, "manifest.json")).Clone();
        tampered[tampered.Length / 2] ^= 1;
        _blob.Files["/manifest.json"] = tampered;

        await Assert.ThrowsAsync<BundleInvalidException>(
            () => _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None));
        AssertX.NoDirectories(_paths.Layers, "*");
    }

    [Fact]
    public async Task A_wrong_signature_is_refused_and_leaves_no_unpacked_folder_behind()
    {
        var signature = (byte[])File.ReadAllBytes(Path.Combine(Fixture, "manifest.sig")).Clone();
        signature[^1] ^= 1;
        _blob.Files["/manifest.sig"] = signature;

        await Assert.ThrowsAsync<BundleInvalidException>(
            () => _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None));
        AssertX.NoDirectories(_paths.Layers, "*");
    }

    [Fact]
    public async Task A_corrupted_layer_is_refused_and_leaves_no_unpacked_folder_behind()
    {
        var corrupted = (byte[])File.ReadAllBytes(Path.Combine(Fixture, "base.tar.gz")).Clone();
        corrupted[^1] ^= 1;
        _blob.Files["/base.tar.gz"] = corrupted;

        await Assert.ThrowsAsync<BundleInvalidException>(
            () => _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None));
        AssertX.NoDirectories(_paths.Layers, "*");
    }

    [Fact]
    public async Task A_wrong_code_key_fails_the_start_and_deletes_the_run_folder()
    {
        await _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None);
        var wrongKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        await Assert.ThrowsAsync<BundleInvalidException>(
            () => _runtime.StartAsync(Assignment(wrongKey), CancellationToken.None));
        AssertX.NoDirectories(_paths.Runs, "*");
    }

    [Fact]
    public async Task A_start_without_a_verified_bundle_is_refused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _runtime.StartAsync(Assignment("AAAA" + new string('A', 40)), CancellationToken.None));
    }

    [Fact]
    public async Task No_bundle_published_is_a_plain_error_so_the_loop_retries()
    {
        _source.Links = null;
        var error = await Assert.ThrowsAsync<RuntimeNotAvailableException>(
            () => _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None));
        Assert.Contains("no bundle is published", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_manifest_version_that_differs_from_the_one_asked_for_is_refused()
    {
        // The route lists 1.2.0 but the assignment asked for 1.3.0: the manifest is signed, yet not the one asked for.
        await Assert.ThrowsAsync<BundleInvalidException>(
            () => _runtime.EnsureBundleAsync("tracking", "1.3.0", null, CancellationToken.None));
    }

    [Fact]
    public async Task Two_simultaneous_ensures_of_the_same_version_share_one_download()
    {
        var first = _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None);
        var second = _runtime.EnsureBundleAsync("tracking", "1.2.0", null, CancellationToken.None);
        await Task.WhenAll(first, second);
        // Both layers and the manifest and signature, once.
        Assert.Equal(5, _blob.Requests.Count);
    }

    [Fact]
    public async Task CleanUpAfterCrash_removes_leftover_run_folders_and_half_finished_layers()
    {
        Directory.CreateDirectory(Path.Combine(_paths.Runs, "01JOLDBUG"));
        Directory.CreateDirectory(_paths.Layers);
        File.WriteAllText(Path.Combine(_paths.Layers, "abc.part"), "half");
        Directory.CreateDirectory(Path.Combine(_paths.Layers, "def.tmp"));

        _runtime.CleanUpAfterCrash();

        AssertX.NoDirectories(_paths.Runs, "*");
        AssertX.NoFiles(_paths.Layers, "*.part");
        AssertX.NoDirectories(_paths.Layers, "*.tmp");
    }

    [Fact]
    public async Task Progress_reports_the_layers_being_downloaded()
    {
        var reports = new List<Preparing>();
        await _runtime.EnsureBundleAsync("tracking", "1.2.0", new ListProgress(reports), CancellationToken.None);
        // The fixture layers are tiny: at least one report, all of them for the asked role and version.
        Assert.NotEmpty(reports);
        Assert.All(reports, r =>
        {
            Assert.Equal("tracking", r.Role);
            Assert.Equal("1.2.0", r.Version);
        });
        Assert.True(reports[^1].DoneMb <= reports[^1].TotalMb);
    }

    /// <summary>A blob host that serves the bytes a test put in by URL path.</summary>
    private sealed class BlobHandler : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            if (!Files.TryGetValue(path, out var bytes))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }

    /// <summary>A sandbox that records the spec and hands back a process the test controls.</summary>
    private sealed class RecordingSandbox : IProcessSandbox
    {
        public List<ProcessSpec> Specs { get; } = [];

        public IRunningProcess Process { get; set; } = new FakeProcess();

        public IRunningProcess Start(ProcessSpec spec)
        {
            Specs.Add(spec);
            return Process;
        }
    }

    private sealed class ListProgress(List<Preparing> reports) : IProgress<Preparing>
    {
        public void Report(Preparing value) => reports.Add(value);
    }
}

internal static class AssertX
{
    public static void NoFiles(string folder, string pattern)
    {
        if (Directory.Exists(folder))
        {
            Assert.Empty(Directory.EnumerateFiles(folder, pattern));
        }
    }

    public static void NoDirectories(string folder, string pattern)
    {
        if (Directory.Exists(folder))
        {
            Assert.Empty(Directory.EnumerateDirectories(folder, pattern));
        }
    }
}
