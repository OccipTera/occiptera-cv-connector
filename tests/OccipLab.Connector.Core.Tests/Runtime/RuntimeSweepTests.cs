using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Api;
using OccipLab.Connector.Security;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// The sweep as the runtime calls it: after a bundle's layers have downloaded, layers no manifest lists are deleted, but only when every
/// configured role is known, never for a role another role's record lists, and not when nothing was downloaded.
/// </summary>
public sealed class RuntimeSweepTests : IDisposable
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bundle");

    private readonly string _data = Path.Combine(Path.GetTempPath(), "fc-rsweep-" + Guid.NewGuid().ToString("N"));
    private readonly FakePaths _paths;
    private readonly FakeBundleSource _source = new();
    private readonly FileHost _blob = new();

    public RuntimeSweepTests()
    {
        _paths = new FakePaths(_data);
        Directory.CreateDirectory(_paths.Layers);
        foreach (var file in new[] { "manifest.json", "manifest.sig", "base.tar.gz", "tracking.tar.gz", "code.fcl" })
        {
            _blob.Files["/" + file] = File.ReadAllBytes(Path.Combine(Fixture, file));
        }

        _source.Links = Links();
    }

    public void Dispose()
    {
        _blob.Dispose();
        _release.Dispose();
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

    private NativeWorkloadRuntime NewRuntime(params string[] roles) => NewRuntime(new NoSandbox(), roles);

    private NativeWorkloadRuntime NewRuntime(IProcessSandbox sandbox, params string[] roles) => new(
        _source, new HttpClient(_blob),
        [Convert.FromBase64String(File.ReadAllText(Path.Combine(Fixture, "public-key.b64"))), _release.ExportSubjectPublicKeyInfo()],
        _paths, sandbox, "win-x64", roles, maxParallelRanges: 1, clock: new FakeClock { AutoAdvance = true });

    private readonly ECDsa _release = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>A second version of the tracking bundle, signed with the test's own key, whose three layers are all different from the fixture's.</summary>
    private BundleLinks PublishVersion2()
    {
        var layers = new List<(BundleLayer Layer, string File, byte[] Bytes)>();
        foreach (var (name, kind) in new[] { ("base", "base"), ("tracking", "role"), ("code", "code") })
        {
            var bytes = kind == "code" ? RandomNumberGenerator.GetBytes(300) : TarGz(name + "-v2");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            layers.Add((new BundleLayer(name, kind, sha, bytes.Length), "v2-" + name, bytes));
            _blob.Files["/v2-" + name] = bytes;
        }

        var manifest = new BundleManifest("tracking", "1.3.0", "win-x64", "tracking_worker.main", layers.Select(l => l.Layer).ToList(),
            "12.8", "570.65", ["7.0", "8.6"], "0.1.0", ["tracking.run"]);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options);
        _blob.Files["/v2-manifest.json"] = manifestBytes;
        _blob.Files["/v2-manifest.sig"] = _release.SignData(manifestBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new BundleLinks("tracking", "1.3.0", "win-x64", Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),
            new SignedLink("https://blob.example.com/v2-manifest.json?sig=one"), new SignedLink("https://blob.example.com/v2-manifest.sig?sig=one"),
            layers.Select(l => new BundleLayerLink(l.Layer.Name, l.Layer.Kind, l.Layer.Sha256, l.Layer.SizeBytes, $"https://blob.example.com/{l.File}?sig=one")).ToList(),
            DateTimeOffset.UtcNow.AddMinutes(30));
    }

    private static byte[] TarGz(string content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "file.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        }

        return output.ToArray();
    }

    private static FakeClock ClockOf(NativeWorkloadRuntime runtime) =>
        (FakeClock)typeof(NativeWorkloadRuntime).GetField("_clock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(runtime)!;

    private bool Present(BundleLinks links) =>
        links.Layers.All(l => File.Exists(Path.Combine(_paths.Layers, l.Sha256 + ".fcl")) || Directory.Exists(LayerStore.FolderFor(_paths.Layers, l.Sha256)));

    private bool Absent(BundleLinks links) =>
        links.Layers.All(l => !File.Exists(Path.Combine(_paths.Layers, l.Sha256 + ".fcl")) && !Directory.Exists(LayerStore.FolderFor(_paths.Layers, l.Sha256)));

    private static Task RunSweep(NativeWorkloadRuntime runtime) =>
        (Task)typeof(NativeWorkloadRuntime).GetMethod("SweepAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(runtime, [CancellationToken.None])!;

    private string BaseFolder() => LayerStore.FolderFor(_paths.Layers, _source.Links!.Layers.First(l => l.Kind == "base").Sha256);

    /// <summary>A layer folder nobody lists: named by twelve characters of its digest, the full digest in its marker.</summary>
    private string PlantLayer(string digest)
    {
        var folder = LayerStore.FolderFor(_paths.Layers, digest);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".layer-sha256"), digest);
        File.WriteAllBytes(Path.Combine(folder, "data.bin"), new byte[10]);
        return folder;
    }

    [Fact]
    public async Task A_layer_no_manifest_lists_is_deleted_after_a_download_and_the_bundles_layers_stay()
    {
        var stale = PlantLayer(new string('a', 64));
        var runtime = NewRuntime("tracking");

        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);

        Assert.False(Directory.Exists(stale));
        foreach (var layer in _source.Links!.Layers)
        {
            Assert.True(File.Exists(Path.Combine(_paths.Layers, layer.Sha256 + ".fcl")) || Directory.Exists(LayerStore.FolderFor(_paths.Layers, layer.Sha256)));
        }

        Assert.True(File.Exists(Path.Combine(_paths.Layers, "tracking.listed")));
    }

    [Fact]
    public async Task Nothing_is_deleted_while_a_configured_role_is_unknown()
    {
        var stale = PlantLayer(new string('a', 64));
        var runtime = NewRuntime("tracking", "training"); // no record and no manifest for training

        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);

        Assert.True(Directory.Exists(stale));
    }

    [Fact]
    public async Task Another_roles_recorded_layers_are_kept_after_a_restart()
    {
        var other = PlantLayer(new string('b', 64));
        var stale = PlantLayer(new string('a', 64));
        LayerStore.WriteListedRecord(_paths.Layers, "training", "2.0.0", [new string('b', 64)]);
        var runtime = NewRuntime("tracking", "training"); // a fresh instance: it knows training only from the record on disk

        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);

        Assert.True(Directory.Exists(other));
        Assert.False(Directory.Exists(stale));
    }

    [Fact]
    public async Task No_sweep_runs_when_the_call_downloaded_nothing()
    {
        var first = NewRuntime("tracking");
        await first.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        var stale = PlantLayer(new string('a', 64));

        var second = NewRuntime("tracking"); // every layer is already here: nothing downloads
        await second.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);

        Assert.True(Directory.Exists(stale));
    }

    [Fact]
    public async Task A_layer_the_sweep_removed_is_fetched_again_when_the_bundle_is_ensured_again()
    {
        var runtime = NewRuntime("tracking");
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        Directory.Delete(BaseFolder(), recursive: true); // what a sweep (or a person) did after the bundle was verified

        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(BaseFolder(), ".layer-sha256")));
    }

    [Fact]
    public async Task A_run_whose_layer_was_removed_after_the_bundle_was_verified_gets_it_back_before_it_starts()
    {
        var sandbox = new AcceptingSandbox();
        var runtime = NewRuntime(sandbox, "tracking");
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        Directory.Delete(BaseFolder(), recursive: true);
        var key = await File.ReadAllTextAsync(Path.Combine(Fixture, "code.key"));

        await using var process = await runtime.StartAsync(
            new Assignment("1001", "01J1ATTEMPT", "tracking.run", new RuntimeSpec("native", "tracking", "1.2.0", "aa", new Secret(key)),
                ["GPU-1"], new RunLimits(60, 4096, 10), new Dictionary<string, string>(), new Secret("run-token-value"), 10, 30),
            CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(BaseFolder(), ".layer-sha256")));
        Assert.Single(sandbox.Specs);
    }

    [Fact]
    public async Task A_role_with_only_a_manifest_that_was_read_is_unknown_and_nothing_is_deleted()
    {
        var stale = PlantLayer(new string('a', 64));
        var runtime = NewRuntime("tracking");
        await runtime.GetPresenceAsync("tracking", "1.2.0", CancellationToken.None); // reads the manifest, records nothing, downloads nothing

        await RunSweep(runtime);

        Assert.True(Directory.Exists(stale));
    }

    [Fact]
    public async Task Layers_a_failed_fetch_finished_stay_for_the_grace_window()
    {
        _blob.Files.Remove("/code.fcl"); // the last layer cannot be downloaded: the fetch fails after the base and role layers were unpacked
        LayerStore.WriteListedRecord(_paths.Layers, "tracking", "0.9.0", [new string('f', 64)]);
        var runtime = NewRuntime("tracking");
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None));
        Assert.True(Directory.Exists(BaseFolder()));

        await RunSweep(runtime);

        Assert.True(Directory.Exists(BaseFolder()));
    }

    [Fact]
    public async Task A_folder_left_without_its_marker_is_replaced_and_the_layer_fetched()
    {
        var baseSha = _source.Links!.Layers.First(l => l.Kind == "base").Sha256;
        var leftover = LayerStore.FolderFor(_paths.Layers, baseSha);
        Directory.CreateDirectory(leftover);
        File.WriteAllBytes(Path.Combine(leftover, "half.bin"), new byte[5]);
        var runtime = NewRuntime("tracking");

        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);

        Assert.Equal(baseSha, File.ReadAllText(Path.Combine(leftover, ".layer-sha256")).Trim());
        Assert.False(File.Exists(Path.Combine(leftover, "half.bin")));
    }

    [Fact]
    public async Task An_older_versions_layers_are_deleted_by_the_next_sweep_once_the_grace_window_is_over()
    {
        var runtime = NewRuntime("tracking");
        var v1 = _source.Links!;
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        var v2 = PublishVersion2();
        _source.Links = v2;
        await runtime.FetchAsync("tracking", "1.3.0", null, CancellationToken.None);
        Assert.True(Present(v1)); // within the grace window the older version is kept
        Assert.True(Present(v2));

        ClockOf(runtime).Advance(TimeSpan.FromDays(8));
        await RunSweep(runtime);

        Assert.True(Absent(v1));
        Assert.True(Present(v2));
    }

    [Fact]
    public async Task An_older_versions_layers_go_oldest_first_while_within_grace_and_over_the_limit()
    {
        var runtime = NewRuntime("tracking");
        var v1 = _source.Links!;
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        var v2 = PublishVersion2();
        _source.Links = v2;
        await runtime.FetchAsync("tracking", "1.3.0", null, CancellationToken.None);
        var baseV1 = LayerStore.FolderFor(_paths.Layers, v1.Layers.First(l => l.Kind == "base").Sha256);
        File.WriteAllBytes(Path.Combine(baseV1, "padding.bin"), new byte[4096]);
        Directory.SetLastWriteTimeUtc(baseV1, DateTime.UtcNow.AddDays(-2)); // the oldest layer of the cache

        var limit = typeof(NativeWorkloadRuntime).GetField("_cacheMaxBytes", BindingFlags.NonPublic | BindingFlags.Instance)!;
        limit.SetValue(runtime, 3_000L); // far below the cache's size, but above what is left once the padded layer is gone

        await RunSweep(runtime);

        // Oldest first: the padded v1 base layer goes, and deleting stops as soon as the cache is within the limit.
        Assert.False(Directory.Exists(baseV1));
        Assert.True(Directory.Exists(LayerStore.FolderFor(_paths.Layers, v1.Layers.First(l => l.Kind == "role").Sha256)));
        Assert.True(Present(v2));
    }

    [Fact]
    public async Task An_older_versions_layers_are_kept_within_the_grace_window_and_deleted_after_it()
    {
        var runtime = NewRuntime("tracking");
        var v1 = _source.Links!;
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        var v2 = PublishVersion2();
        _source.Links = v2;
        await runtime.FetchAsync("tracking", "1.3.0", null, CancellationToken.None);

        ClockOf(runtime).Advance(TimeSpan.FromDays(2));
        await RunSweep(runtime);

        Assert.True(Present(v1)); // within the grace window the older version is kept
        Assert.True(Present(v2));

        ClockOf(runtime).Advance(TimeSpan.FromDays(6));
        await RunSweep(runtime);

        Assert.True(Absent(v1));
        Assert.True(Present(v2));
    }

    [Fact]
    public async Task A_role_that_alternates_between_two_versions_keeps_both_versions_layers_without_re_downloading()
    {
        var runtime = NewRuntime("tracking");
        var v1 = _source.Links!;
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        var v2 = PublishVersion2();
        _source.Links = v2;
        await runtime.FetchAsync("tracking", "1.3.0", null, CancellationToken.None);

        ClockOf(runtime).Advance(TimeSpan.FromDays(2));
        await RunSweep(runtime);

        // The second fetch of v1 finds its layers already present: the route is not called again at all (the manifest is cached in memory).
        var requestsBefore = _source.Requests.Count;
        _source.Links = v1;
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);

        Assert.True(Present(v1));
        Assert.True(Present(v2));
        Assert.Equal(requestsBefore, _source.Requests.Count); // no route call, no layer downloads
    }

    [Fact]
    public async Task A_run_in_flight_on_an_older_version_keeps_that_versions_layers_after_the_grace_window()
    {
        var sandbox = new AcceptingSandbox();
        var runtime = NewRuntime(sandbox, "tracking");
        var v1 = _source.Links!;
        await runtime.FetchAsync("tracking", "1.2.0", null, CancellationToken.None);
        var key = await File.ReadAllTextAsync(Path.Combine(Fixture, "code.key"));
        await using var process = await runtime.StartAsync(
            new Assignment("1001", "01J1ATTEMPT", "tracking.run", new RuntimeSpec("native", "tracking", "1.2.0", "aa", new Secret(key)),
                ["GPU-1"], new RunLimits(60, 4096, 10), new Dictionary<string, string>(), new Secret("run-token-value"), 10, 30),
            CancellationToken.None);
        var v2 = PublishVersion2();
        _source.Links = v2;
        await runtime.FetchAsync("tracking", "1.3.0", null, CancellationToken.None);

        ClockOf(runtime).Advance(TimeSpan.FromDays(8));
        await RunSweep(runtime);

        Assert.True(Present(v1)); // the run holds v1
        Assert.True(Present(v2));
    }

    private sealed class FileHost : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Files.TryGetValue(request.RequestUri!.AbsolutePath, out var bytes))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Headers.Range?.Ranges.FirstOrDefault() is not { } range)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }

            var start = range.From!.Value;
            var end = Math.Min(range.To ?? bytes.Length - 1L, bytes.Length - 1L);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes.AsSpan((int)start, (int)(end + 1 - start)).ToArray()),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class NoSandbox : IProcessSandbox
    {
        public IRunningProcess Start(ProcessSpec spec) => throw new NotSupportedException("no worker is started in these tests");
    }

    private sealed class AcceptingSandbox : IProcessSandbox
    {
        public List<ProcessSpec> Specs { get; } = [];

        public IRunningProcess Start(ProcessSpec spec)
        {
            Specs.Add(spec);
            return new FakeProcess();
        }
    }
}
