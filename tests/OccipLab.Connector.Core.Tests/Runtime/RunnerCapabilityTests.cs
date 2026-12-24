using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// The runner capability's access entries (#311). Windows only: they are set on real folders under the temp folder and read back, never on the
/// connector's own data. Each test returns at once on another operating system.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RunnerCapabilityTests : IDisposable
{
    private const FileSystemRights LayerRights = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
    private const FileSystemRights WeightsRights = FileSystemRights.Read | FileSystemRights.Synchronize;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "fc-runner-" + Guid.NewGuid().ToString("N"));
    private readonly string _layers;

    public RunnerCapabilityTests()
    {
        _layers = Path.Combine(_root, "layers");
        Directory.CreateDirectory(_layers);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static List<FileSystemAccessRule> RulesFor(string path, SecurityIdentifier sid, bool isFile = false)
    {
        var rules = isFile
            ? new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier))
            : new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier));
        return rules.Cast<FileSystemAccessRule>().Where(r => r.IdentityReference.Equals(sid)).ToList();
    }

    private static (byte[] Archive, BundleLayer Layer) MakeLayer()
    {
        var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "lib/python.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("python")) });
        }

        var bytes = buffer.ToArray();
        return (bytes, new BundleLayer("base", LayerKinds.Base, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length));
    }

    private static LayerStore Store(RangeHttpHandler blob, RunnerCapability access) =>
        new(new LayerDownloader(new HttpClient(blob), new FakeClock { AutoAdvance = true }, 1, 10_000), access);

    private static Task Ensure(LayerStore store, string root, BundleLayer layer) =>
        store.EnsureAsync(root, layer, () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None);

    [Fact]
    public void The_capability_sid_is_derived_from_the_exact_name_and_is_the_same_every_time()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var first = RunnerCapability.DeriveSid();
        Assert.StartsWith("S-1-15-3-", first.Value, StringComparison.Ordinal);
        Assert.Equal(first, RunnerCapability.DeriveSid());
        Assert.Equal("cvfoundryTrainingRunner", RunnerCapability.CapabilityName);
    }

    [Fact]
    public async Task A_verified_layer_gets_one_inheritable_read_execute_entry_and_nothing_else_does()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var access = new RunnerCapability();
        var sid = RunnerCapability.DeriveSid();
        var (archive, layer) = MakeLayer();
        var code = Encoding.UTF8.GetBytes("the code layer");
        var codeLayer = new BundleLayer("code", LayerKinds.Code, Convert.ToHexStringLower(SHA256.HashData(code)), code.Length);
        using var blob = new RangeHttpHandler { Content = archive };

        await Ensure(Store(blob, access), _layers, layer);
        blob.Content = code;
        await Ensure(Store(blob, access), _layers, codeLayer);

        var folder = LayerStore.FolderFor(_layers, layer.Sha256);
        var entry = Assert.Single(RulesFor(folder, sid));
        Assert.Equal(AccessControlType.Allow, entry.AccessControlType);
        Assert.Equal(LayerRights, entry.FileSystemRights);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, entry.InheritanceFlags);
        Assert.True(File.Exists(Path.Combine(folder, ".layer-sha256")));
        Assert.NotEmpty(RulesFor(Path.Combine(folder, "lib", "python.txt"), sid, isFile: true)); // inherited by the content

        Assert.Empty(RulesFor(Path.Combine(_layers, codeLayer.Sha256 + ".fcl"), sid, isFile: true));
        Assert.Empty(RulesFor(_layers, sid));
        Assert.Empty(RulesFor(_root, sid));
    }

    [Fact]
    public async Task A_tampered_layer_is_refused_and_gets_no_entry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (archive, layer) = MakeLayer();
        var tampered = (byte[])archive.Clone();
        tampered[^3] ^= 0xFF; // same length, other content
        using var blob = new RangeHttpHandler { Content = tampered };

        await Assert.ThrowsAsync<BundleInvalidException>(() => Ensure(Store(blob, new RunnerCapability()), _layers, layer));

        Assert.False(Directory.Exists(LayerStore.FolderFor(_layers, layer.Sha256)));
        Assert.False(Directory.Exists(LayerStore.FolderFor(_layers, layer.Sha256) + ".tmp"));
    }

    [Fact]
    public void The_start_up_pass_covers_existing_layers_once_and_skips_what_is_not_a_layer()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var access = new RunnerCapability();
        var sid = RunnerCapability.DeriveSid();
        var made = Path.Combine(_layers, "aaaaaaaaaaaa");
        var half = Path.Combine(_layers, "bbbbbbbbbbbb.tmp");
        var stranger = Path.Combine(_layers, "cccccccccccc"); // a folder with no marker is not a layer
        Directory.CreateDirectory(made);
        File.WriteAllText(Path.Combine(made, ".layer-sha256"), new string('a', 64));
        Directory.CreateDirectory(half);
        Directory.CreateDirectory(stranger);
        var store = Store(new RangeHttpHandler(), access);

        Assert.Equal(0, store.GrantExisting(_layers));
        Assert.Equal(0, store.GrantExisting(_layers));

        Assert.Single(RulesFor(made, sid));
        Assert.Empty(RulesFor(half, sid));
        Assert.Empty(RulesFor(stranger, sid));
        Assert.Empty(RulesFor(_layers, sid));
    }

    [Fact]
    public void The_weights_folder_is_created_and_gets_one_read_entry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var access = new RunnerCapability();
        var sid = RunnerCapability.DeriveSid();
        var models = Path.Combine(_root, "models", "training");
        var weights = Path.Combine(models, "weights");

        Assert.True(access.GrantWeights(weights));
        Assert.True(access.GrantWeights(weights));

        var entry = Assert.Single(RulesFor(weights, sid));
        Assert.Equal(WeightsRights, entry.FileSystemRights);
        Assert.Equal(FileSystemRights.Read | FileSystemRights.Synchronize, entry.FileSystemRights);
        Assert.Equal(0, (int)(entry.FileSystemRights & (FileSystemRights.ExecuteFile | FileSystemRights.WriteData | FileSystemRights.Delete)));
        Assert.Empty(RulesFor(models, sid));
        Assert.Empty(RulesFor(Path.Combine(_root, "models"), sid));
    }

    [Fact]
    public void A_folder_that_cannot_be_changed_is_reported_not_thrown()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(new RunnerCapability().GrantLayer(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void Doctor_line_says_which_it_is_and_the_probe_never_throws()
    {
        Assert.Equal("Runner sandbox: AppContainer available", RunnerSandboxProbe.Describe(true));
        Assert.Equal("Runner sandbox: not available (external model families run in the cloud only)", RunnerSandboxProbe.Describe(false));
        var available = RunnerSandboxProbe.IsAvailable();
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(available);
        }
    }

    private sealed class CountingAccess : OccipLab.Connector.Platform.IRunnerAccess
    {
        public List<string> Layers { get; } = [];

        public bool GrantLayer(string folder)
        {
            Layers.Add(folder);
            return true;
        }

        public bool GrantWeights(string weightsFolder) => true;
    }

    [Fact]
    public async Task A_tampered_layer_never_reaches_the_grant()
    {
        var (archive, layer) = MakeLayer();
        var tampered = (byte[])archive.Clone();
        tampered[^3] ^= 0xFF;
        using var blob = new RangeHttpHandler { Content = tampered };
        var stub = new CountingAccess();
        var store = new LayerStore(new LayerDownloader(new HttpClient(blob), new FakeClock { AutoAdvance = true }, 1, 10_000), stub);

        await Assert.ThrowsAsync<BundleInvalidException>(() => Ensure(store, _layers, layer));

        Assert.Empty(stub.Layers);
    }

    [Fact]
    public async Task A_good_layer_is_granted_once_before_it_is_in_place()
    {
        var (archive, layer) = MakeLayer();
        using var blob = new RangeHttpHandler { Content = archive };
        var stub = new CountingAccess();
        var store = new LayerStore(new LayerDownloader(new HttpClient(blob), new FakeClock { AutoAdvance = true }, 1, 10_000), stub);

        await Ensure(store, _layers, layer);

        Assert.Equal([LayerStore.FolderFor(_layers, layer.Sha256) + ".tmp"], stub.Layers);
    }

    [Fact]
    public void The_start_up_pass_skips_a_marker_that_does_not_match_the_folder_and_a_link()
    {
        var stub = new CountingAccess();
        var store = new LayerStore(new LayerDownloader(new HttpClient(new RangeHttpHandler()), new FakeClock { AutoAdvance = true }, 1, 10_000), stub);
        var good = Path.Combine(_layers, "aaaaaaaaaaaa");
        var wrong = Path.Combine(_layers, "bbbbbbbbbbbb"); // its marker names another digest
        var empty = Path.Combine(_layers, "cccccccccccc"); // an empty marker
        foreach (var (folder, text) in new[] { (good, new string('a', 64)), (wrong, new string('d', 64)), (empty, string.Empty) })
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, ".layer-sha256"), text);
        }

        var target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, ".layer-sha256"), new string('e', 64));
        var link = Path.Combine(_layers, "eeeeeeeeeeee");
        var linked = true;
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            linked = false; // no right to make a link on this machine; the other cases still run
        }

        Assert.Equal(0, store.GrantExisting(_layers));

        Assert.Equal([good], stub.Layers);
        Assert.True(!linked || !stub.Layers.Contains(link));
    }
}
