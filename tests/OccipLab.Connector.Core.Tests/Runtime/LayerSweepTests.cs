using System.Collections.Concurrent;
using System.Reflection;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// The layer sweep (<see cref="LayerStore.SweepAsync"/>): which layers it deletes, which it never touches, and how it keeps the cache within
/// the limit. Each test builds layer folders and <c>.fcl</c> code files in a temp folder the way the store does (a folder named by twelve
/// characters of the digest, its full digest in a <c>.layer-sha256</c> marker) and asserts one rule of the sweep.
/// </summary>
public sealed class LayerSweepTests : IDisposable
{
    private const string MarkerName = ".layer-sha256";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "fc-sweep-" + Guid.NewGuid().ToString("N"));
    private readonly LayerStore _store;

    public LayerSweepTests()
    {
        Directory.CreateDirectory(_root);
        _store = new LayerStore(new LayerDownloader(new HttpClient(), new FakeClock()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private Task<SweepResult> Sweep(IReadOnlySet<string>? listed = null, IReadOnlySet<string>? inUse = null, IReadOnlySet<string>? grace = null, long maxBytes = 0) =>
        _store.SweepAsync(_root, listed ?? Set(), inUse ?? Set(), grace ?? Set(), maxBytes, CancellationToken.None);

    private static HashSet<string> Set(params string[] digests) => new(digests, StringComparer.Ordinal);

    private static string Digest(char c) => new string(c, 64);

    /// <summary>A real layer folder: named by the first twelve characters of the digest, its full digest in the marker, and an optional data file of a known size.</summary>
    private string MakeLayerFolder(string digest, long dataSize = 0, TimeSpan? markerAge = null, string? root = null)
    {
        var folder = LayerStore.FolderFor(root ?? _root, digest);
        Directory.CreateDirectory(folder);
        var marker = Path.Combine(folder, MarkerName);
        File.WriteAllText(marker, digest);
        if (dataSize > 0)
        {
            File.WriteAllBytes(Path.Combine(folder, "data.bin"), new byte[dataSize]);
        }

        if (markerAge is { } age)
        {
            File.SetLastWriteTimeUtc(marker, (DateTimeOffset.UtcNow - age).UtcDateTime);
        }

        return folder;
    }

    private string MakeCodeFile(string digest, long size = 100)
    {
        var path = Path.Combine(_root, digest + ".fcl");
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    [Fact]
    public async Task A_marker_that_is_not_64_lowercase_hex_makes_the_folder_no_layer()
    {
        var upper = MakeLayerFolder(new string('A', 64)); // uppercase: not a digest the store writes
        var shortOne = MakeLayerFolder(new string('b', 20)); // too short to be a sha256

        var result = await Sweep();

        Assert.Equal(0, result.Deleted);
        Assert.True(Directory.Exists(upper));
        Assert.True(Directory.Exists(shortOne));
    }

    [Fact]
    public void A_marker_that_cannot_be_read_right_now_is_not_treated_as_no_marker_at_start_up()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // exclusive file locks are a Windows behaviour
        }

        var folder = MakeLayerFolder(Digest('c'), dataSize: 5);
        var absent = MakeLayerFolder(Digest('d'), dataSize: 5);
        File.Delete(Path.Combine(absent, MarkerName));
        using (new FileStream(Path.Combine(folder, MarkerName), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            LayerStore.RemoveLeftovers(_root);
        }

        Assert.True(Directory.Exists(folder)); // the marker was only locked, so it may well be a layer
        Assert.False(Directory.Exists(absent)); // no marker at all: a leftover
    }

    [Fact]
    public async Task An_unlisted_layer_folder_is_deleted()
    {
        var digest = Digest('a');
        MakeLayerFolder(digest);

        var result = await Sweep();

        Assert.Equal(1, result.Deleted);
        Assert.False(Directory.Exists(LayerStore.FolderFor(_root, digest)));
    }

    [Fact]
    public async Task An_unlisted_code_file_is_deleted()
    {
        var digest = Digest('b');
        MakeCodeFile(digest);

        var result = await Sweep();

        Assert.Equal(1, result.Deleted);
        Assert.False(File.Exists(Path.Combine(_root, digest + ".fcl")));
    }

    [Fact]
    public async Task A_listed_layer_is_never_deleted()
    {
        var digest = Digest('c');
        MakeLayerFolder(digest);

        var result = await Sweep(listed: Set(digest));

        Assert.Equal(0, result.Deleted);
        Assert.True(Directory.Exists(LayerStore.FolderFor(_root, digest)));
    }

    [Fact]
    public async Task A_layer_a_run_is_using_is_never_deleted()
    {
        var digest = Digest('d');
        MakeLayerFolder(digest);

        var result = await Sweep(inUse: Set(digest));

        Assert.Equal(0, result.Deleted);
        Assert.True(Directory.Exists(LayerStore.FolderFor(_root, digest)));
    }

    [Fact]
    public async Task A_grace_layer_is_kept_while_the_cache_is_within_the_limit()
    {
        var digest = Digest('e');
        MakeLayerFolder(digest, dataSize: 1000);

        var result = await Sweep(grace: Set(digest), maxBytes: 1024 * 1024);

        Assert.Equal(0, result.Deleted);
        Assert.True(Directory.Exists(LayerStore.FolderFor(_root, digest)));
    }

    [Fact]
    public async Task Over_the_limit_the_grace_layers_go_oldest_first_and_stop_once_under()
    {
        var oldest = Digest('1');
        var middle = Digest('2');
        var newest = Digest('3');
        MakeLayerFolder(oldest, dataSize: 1000, markerAge: TimeSpan.FromHours(3));
        MakeLayerFolder(middle, dataSize: 1000, markerAge: TimeSpan.FromHours(2));
        MakeLayerFolder(newest, dataSize: 1000, markerAge: TimeSpan.FromHours(1));

        // Each layer folder holds a 1000-byte file plus its marker; a limit between one and two folders' worth drops the two oldest only.
        var result = await Sweep(grace: Set(oldest, middle, newest), maxBytes: 1500);

        Assert.Equal(2, result.Deleted);
        Assert.False(Directory.Exists(LayerStore.FolderFor(_root, oldest)));
        Assert.False(Directory.Exists(LayerStore.FolderFor(_root, middle)));
        Assert.True(Directory.Exists(LayerStore.FolderFor(_root, newest)), "the newest grace layer stays once the cache is under the limit");
    }

    [Fact]
    public async Task Over_the_limit_with_only_listed_layers_nothing_is_deleted()
    {
        var listed = Digest('f');
        MakeLayerFolder(listed, dataSize: 1000);

        var result = await Sweep(listed: Set(listed), maxBytes: 1);

        Assert.Equal(0, result.Deleted);
        Assert.True(Directory.Exists(LayerStore.FolderFor(_root, listed)), "a listed layer is never removed to meet the limit");
    }

    [Fact]
    public void A_half_deleted_folder_with_no_marker_is_not_present_and_remove_leftovers_clears_it()
    {
        var digest = Digest('0');
        var folder = MakeLayerFolder(digest);
        File.Delete(Path.Combine(folder, MarkerName)); // what a sweep whose folder delete failed leaves behind

        var layer = new OccipLab.Connector.Bundles.BundleLayer("base", OccipLab.Connector.Bundles.LayerKinds.Base, digest, 100);
        Assert.False(LayerStore.IsPresent(_root, layer));

        LayerStore.RemoveLeftovers(_root);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task The_marker_goes_before_the_folder_so_a_failed_folder_delete_leaves_no_present_layer()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // an open file handle only blocks deletion on Windows
        }

        var digest = Digest('9');
        var folder = MakeLayerFolder(digest, dataSize: 100);
        using var held = new FileStream(Path.Combine(folder, "data.bin"), FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await Sweep();

        Assert.Equal(1, result.SkippedFailed); // the folder could not be removed, so the layer is counted as skipped
        Assert.Equal(0, result.Deleted);
        Assert.False(File.Exists(Path.Combine(folder, MarkerName)), "the marker is deleted first, so the layer is no longer present");

        var layer = new OccipLab.Connector.Bundles.BundleLayer("base", OccipLab.Connector.Bundles.LayerKinds.Base, digest, 100);
        Assert.False(LayerStore.IsPresent(_root, layer));
    }

    [Fact]
    public async Task Part_files_tmp_folders_and_unrelated_files_are_never_touched()
    {
        var digest = Digest('7');
        MakeLayerFolder(digest);
        File.WriteAllText(Path.Combine(_root, digest + ".part"), "half");
        File.WriteAllText(Path.Combine(_root, digest + ".part.ok"), "10");
        Directory.CreateDirectory(Path.Combine(_root, "deadbeefdead.tmp"));
        File.WriteAllText(Path.Combine(_root, "tracking.listed"), "{}");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "keep");

        var result = await Sweep();

        Assert.Equal(1, result.Deleted); // only the unlisted layer folder
        Assert.False(Directory.Exists(LayerStore.FolderFor(_root, digest)));
        Assert.True(File.Exists(Path.Combine(_root, digest + ".part")));
        Assert.True(File.Exists(Path.Combine(_root, digest + ".part.ok")));
        Assert.True(Directory.Exists(Path.Combine(_root, "deadbeefdead.tmp")));
        Assert.True(File.Exists(Path.Combine(_root, "tracking.listed")));
        Assert.True(File.Exists(Path.Combine(_root, "notes.txt")));
    }

    [Fact]
    public async Task A_reparse_point_is_neither_deleted_nor_followed()
    {
        var digest = Digest('b');
        var outside = Path.Combine(Path.GetTempPath(), "fc-sweep-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            MakeLayerFolder(digest, root: outside); // a real layer folder outside the sweep root, reached only through the link
            var link = Path.Combine(_root, digest[..LayerStore.FolderNameLength]);
            try
            {
                Directory.CreateSymbolicLink(link, outside);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return; // symlink creation needs a privilege this machine may not grant
            }

            var result = await Sweep();

            Assert.Equal(0, result.Deleted);
            Assert.True(Directory.Exists(link), "the reparse point is never deleted");
            Assert.True(File.Exists(Path.Combine(outside, digest[..LayerStore.FolderNameLength], MarkerName)), "the link is never followed");
        }
        finally
        {
            TryDeleteSymbolicLink(Path.Combine(_root, digest[..LayerStore.FolderNameLength]));
            if (Directory.Exists(outside))
            {
                Directory.Delete(outside, recursive: true);
            }
        }
    }

    private static void TryDeleteSymbolicLink(string link)
    {
        try
        {
            if (Directory.Exists(link) || File.Exists(link))
            {
                Directory.Delete(link, recursive: false);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task A_layer_whose_download_lock_is_held_is_skipped()
    {
        var digest = Digest('5');
        MakeLayerFolder(digest);

        // Hold the per-digest download lock the same way EnsureAsync does, so the sweep finds it busy.
        var gate = LocksOf(_store).GetOrAdd(digest, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var result = await Sweep();
            Assert.Equal(1, result.SkippedFailed);
            Assert.Equal(0, result.Deleted);
            Assert.True(Directory.Exists(LayerStore.FolderFor(_root, digest)));
        }
        finally
        {
            gate.Release();
        }

        var after = await Sweep();
        Assert.Equal(1, after.Deleted);
        Assert.False(Directory.Exists(LayerStore.FolderFor(_root, digest)));
    }

    [Fact]
    public async Task A_protected_unlisted_layer_outside_grace_is_kept()
    {
        var digest = Digest('6');
        MakeLayerFolder(digest);

        var result = await _store.SweepAsync(_root, Set(), Set(), Set(), 0, CancellationToken.None, d => d == digest);

        Assert.Equal(0, result.Deleted);
        Assert.Equal(1, result.SkippedFailed);
        Assert.True(Directory.Exists(LayerStore.FolderFor(_root, digest)));
    }

    [Fact]
    public async Task An_unprotected_unlisted_layer_is_deleted_when_the_callback_says_false()
    {
        var digest = Digest('7');
        MakeLayerFolder(digest);

        var result = await _store.SweepAsync(_root, Set(), Set(), Set(), 0, CancellationToken.None, _ => false);

        Assert.Equal(1, result.Deleted);
        Assert.False(Directory.Exists(LayerStore.FolderFor(_root, digest)));
    }

    [Fact]
    public async Task Over_the_limit_a_protected_grace_layer_survives_while_an_unprotected_one_is_dropped()
    {
        var oldest = Digest('8');
        var newer = Digest('9');
        MakeLayerFolder(oldest, dataSize: 1000, markerAge: TimeSpan.FromHours(3));
        MakeLayerFolder(newer, dataSize: 1000, markerAge: TimeSpan.FromHours(1));

        // Over the limit, the oldest grace layer would go first; it is protected, so the sweep moves on and drops the next one.
        var result = await _store.SweepAsync(_root, Set(), Set(), Set(oldest, newer), 1500, CancellationToken.None, d => d == oldest);

        Assert.Equal(1, result.Deleted);
        Assert.True(Directory.Exists(LayerStore.FolderFor(_root, oldest)), "the protected grace layer stays");
        Assert.False(Directory.Exists(LayerStore.FolderFor(_root, newer)), "the unprotected grace layer is dropped");
    }

    [Fact]
    public async Task The_callback_is_asked_only_about_layers_about_to_be_deleted()
    {
        var listed = Digest('a');
        var inUse = Digest('b');
        var unlisted = Digest('c');
        MakeLayerFolder(listed);
        MakeLayerFolder(inUse);
        MakeLayerFolder(unlisted);
        var asked = new List<string>();

        await _store.SweepAsync(_root, Set(listed), Set(inUse), Set(), 0, CancellationToken.None, d => { asked.Add(d); return false; });

        Assert.Equal(new[] { unlisted }, asked);
    }

    private static ConcurrentDictionary<string, SemaphoreSlim> LocksOf(LayerStore store) =>
        (ConcurrentDictionary<string, SemaphoreSlim>)typeof(LayerStore)
            .GetField("_locks", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(store)!;
}