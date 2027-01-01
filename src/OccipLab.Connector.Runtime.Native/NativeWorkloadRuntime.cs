using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Runtime.Native;

/// <summary>
/// The native runtime (04 sections 4 and 6, design 10): it gets a bundle's links from the API, downloads the layers the machine does
/// not hold (resumable, in ranges, in parallel), verifies and unpacks them once, and starts the worker for an assignment from the
/// verified manifest. The manifest is verified before anything in it is believed, and a manifest whose version differs from the one
/// asked for is refused even though it is signed.
/// </summary>
public sealed partial class NativeWorkloadRuntime : IWorkloadRuntime, IRuntimeBundles
{
    private const int MaxManifestBytes = 256 * 1024;
    private const int MaxSignatureBytes = 1024;

    /// <summary>How long a bundle's layers are kept after they were last made present, so a role that alternates between two versions does not re-download them; cache.maxGb still bounds the cache because over-limit grace layers go oldest first.</summary>
    private static readonly TimeSpan LayerGrace = TimeSpan.FromDays(7);

    /// <summary>How long the links of one request are reused (the server signs them for 30 minutes).</summary>
    private static readonly TimeSpan LinkReuse = TimeSpan.FromMinutes(20);

    private readonly IBundleSource _bundles;
    private readonly HttpClient _http;
    private readonly ManifestVerifier _verifier;
    private readonly LayerStore _store;
    private readonly IRunnerAccess? _runnerAccess;
    private readonly IPaths _paths;
    private readonly IProcessSandbox _sandbox;
    private readonly string _platform;
    private readonly string? _proxy;
    private readonly Func<long> _installedRamMb;
    private readonly IClock _clock;

    private readonly ConcurrentDictionary<(string Role, string Version), BundleManifest> _verified = new();
    private readonly ConcurrentDictionary<(string Role, string Version), SemaphoreSlim> _ensuring = new();
    private readonly ConcurrentDictionary<(string Role, string Version), BundleManifest> _manifests = new();
    private readonly ConcurrentDictionary<(string Role, string Version), (BundleLinks Links, DateTimeOffset At)> _links = new();
    private readonly ConcurrentDictionary<(string Role, string Version), SemaphoreSlim> _manifestGates = new();

    /// <summary>When each (role, version) was last made present, for the sweep's grace window (the last seven days).</summary>
    private readonly ConcurrentDictionary<(string Role, string Version), DateTimeOffset> _ensuredAt = new();

    /// <summary>How many <see cref="FetchAsync"/> calls are running per (role, version): a bundle being fetched is in use.</summary>
    private readonly ConcurrentDictionary<(string Role, string Version), int> _fetching = new();

    /// <summary>How many runs are in flight per (role, version): a bundle a run holds is in use, however old its manifest is.</summary>
    private readonly ConcurrentDictionary<(string Role, string Version), int> _inUse = new();

    /// <summary>The latest listed-layers record per role, in memory; a role absent from it is read from disk the first time it is needed.</summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _records = new(StringComparer.Ordinal);

    /// <summary>The manifest of the version of each role that was made present last: the one the machine keeps as current.</summary>
    private readonly ConcurrentDictionary<string, BundleManifest> _latest = new(StringComparer.Ordinal);

    /// <summary>One sweep at a time: a sweep that finds the gate busy is skipped, and the next download sweeps.</summary>
    private int _sweeping;

    private readonly long _cacheMaxBytes;

    /// <summary>
    /// The roles this runtime runs, from the connector's config: a new workload needs no connector release, so the list is what the
    /// machine was told to run, not what the code knows.
    /// </summary>
    public NativeWorkloadRuntime(
        IBundleSource bundles,
        HttpClient http,
        IReadOnlyList<byte[]> trustedKeys,
        IPaths paths,
        IProcessSandbox sandbox,
        string platform,
        IReadOnlyList<string> roles,
        string? proxy = null,
        int maxParallelRanges = LayerDownloader.DefaultMaxParallel,
        IClock? clock = null,
        Func<long>? installedRamMb = null,
        int rangeBytes = LayerDownloader.RangeBytes,
        IRunnerAccess? runnerAccess = null,
        int cacheMaxGb = 50)
    {
        ArgumentNullException.ThrowIfNull(bundles);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(roles);
        _bundles = bundles;
        _http = http;
        _verifier = new ManifestVerifier(trustedKeys);
        _clock = clock ?? new RealClock();
        _cacheMaxBytes = (long)cacheMaxGb * 1024L * 1024L * 1024L;
        _store = new LayerStore(new LayerDownloader(http, _clock, maxParallelRanges, rangeBytes), runnerAccess);
        _runnerAccess = runnerAccess;
        _paths = paths;
        _sandbox = sandbox;
        _platform = platform;
        _proxy = proxy;
        _installedRamMb = installedRamMb ?? (() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024));
        Roles = roles.Distinct(StringComparer.Ordinal).ToList();
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex AttemptId();

    public IReadOnlyCollection<string> Roles { get; }

    /// <summary>Called with a count (never a path) when the runner's read access could not be set as a run starts; the host logs it.</summary>
    public Action<int>? RunnerAccessFailed { get; set; }

    /// <summary>Called with (bytes the layer cache still holds, the limit in bytes), never a path, when a sweep leaves the cache over <c>cache.maxGb</c> because the layers that are kept alone exceed it; the host logs it.</summary>
    public Action<long, long>? CacheOverLimit { get; set; }

    /// <summary>Removes what a crash left behind: run folders under <c>runs/</c> and half-finished layers under <c>layers/</c>.</summary>
    public void CleanUpAfterCrash()
    {
        if (Directory.Exists(_paths.Runs))
        {
            foreach (var folder in Directory.EnumerateDirectories(_paths.Runs))
            {
                DeleteFolderQuietly(folder);
            }
        }

        LayerStore.RemoveLeftovers(_paths.Layers);
    }

    /// <summary>
    /// Windows, once at start: the runner capability gets read and execute on every unpacked layer already here and read on each role's <c>weights</c>
    /// folder (created when missing). Idempotent. Returns how many could not be set (the runner then fails closed); nothing is logged with a path.
    /// </summary>
    public int GrantRunnerAccess()
    {
        if (_runnerAccess is null)
        {
            return 0;
        }

        var failed = _store.GrantExisting(_paths.Layers);
        foreach (var role in Roles)
        {
            if (!_runnerAccess.GrantWeights(Path.Combine(_paths.RoleModels(role), "weights")))
            {
                failed++;
            }
        }

        return failed;
    }

    public Task EnsureBundleAsync(string role, string version, IProgress<Preparing>? progress, CancellationToken cancellationToken)
    {
        IProgress<BundleProgress>? bytes = null;
        if (progress is not null)
        {
            var reportedMb = -1;
            bytes = new DirectProgress<BundleProgress>(p =>
            {
                var mb = (int)(p.DoneBytes >> 20);
                if (mb != reportedMb)
                {
                    reportedMb = mb;
                    progress.Report(new Preparing(role, version, mb, (int)(p.TotalBytes >> 20)));
                }
            });
        }

        return FetchAsync(role, version, bytes, cancellationToken);
    }

    public async Task<BundlePresence> GetPresenceAsync(string role, string version, CancellationToken cancellationToken)
    {
        var (manifest, _) = await GetManifestAsync(role, version, cancellationToken).ConfigureAwait(false);
        var layers = manifest.Layers
            .Select(l =>
            {
                var present = LayerStore.IsPresent(_paths.Layers, l);
                return new LayerPresence(l.Sha256, l.Kind, l.SizeBytes, present, present ? 0 : LayerStore.PartialBytes(_paths.Layers, l));
            })
            .ToList();
        return new BundlePresence(role, version, layers);
    }

    public void DeleteUnfinished(IEnumerable<string> layerSha256)
    {
        ArgumentNullException.ThrowIfNull(layerSha256);
        foreach (var sha256 in layerSha256)
        {
            LayerStore.DeleteUnfinished(_paths.Layers, sha256);
        }
    }

    public async Task FetchAsync(string role, string version, IProgress<BundleProgress>? progress, CancellationToken cancellationToken)
    {
        var key = (role, version);
        _fetching.AddOrUpdate(key, 1, (_, count) => count + 1);
        var downloaded = false;
        var gate = _ensuring.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        var gateHeld = false;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateHeld = true;
            if (_verified.TryGetValue(key, out var alreadyVerified))
            {
                if (AllPresent(alreadyVerified))
                {
                    _ensuredAt[key] = _clock.UtcNow;
                    RecordListed(role, alreadyVerified); // keeps this version listed (and its grace fresh) when another version was recorded since
                    return; // a simultaneous call already made the bundle present
                }

                // A sweep (or anything else) removed a layer since this bundle was verified: what was verified is no longer there, so it is made present again.
                _verified.TryRemove(key, out _);
                _links.TryRemove(key, out _);
            }

            var (manifest, links) = await GetManifestAsync(role, version, cancellationToken).ConfigureAwait(false);
            // From here the bundle's layers are in the grace window even if this fetch fails or is interrupted: layers it finished are not deleted as unlisted.
            _ensuredAt[key] = _clock.UtcNow;
            if (links is not null)
            {
                _links[(role, version)] = (links, _clock.UtcNow);
            }
            else if (_links.TryGetValue((role, version), out var kept) && _clock.UtcNow - kept.At < LinkReuse)
            {
                // A resume (a pause, or a retry after a failure) uses the links of the first request while they are valid, so it does not
                // depend on the OccipLab server answering again; a link that has expired anyway is replaced when the blob host says so.
                links = kept.Links;
            }

            // Progress is over the layers that are actually downloaded: a layer that is already present costs nothing.
            var missing = manifest.Layers.Where(l => !LayerStore.IsPresent(_paths.Layers, l)).ToList();
            downloaded = missing.Count > 0;
            var total = missing.Sum(l => l.SizeBytes);
            var finished = 0L;
            progress?.Report(new BundleProgress(0, total));

            foreach (var layer in missing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var layerStart = finished;
                var reporting = new DirectProgress<long>(bytes => progress?.Report(new BundleProgress(layerStart + bytes, total)));

                // The first link is the one the route already gave; a fresh answer is asked for only when one expires.
                var useGiven = links is not null;
                Func<Task<string>> freshUrl = async () =>
                {
                    if (!useGiven || links is null)
                    {
                        links = await _bundles.GetBundleAsync(role, _platform, cancellationToken).ConfigureAwait(false)
                            ?? throw new BundleInvalidException("the bundle links could not be renewed");
                        _links[(role, version)] = (links, _clock.UtcNow);
                    }

                    useGiven = false;
                    return links.Layers.FirstOrDefault(l => string.Equals(l.Sha256, layer.Sha256, StringComparison.Ordinal))?.Url
                        ?? throw new RuntimeNotAvailableException("the download links the server gave do not include a layer of this runtime");
                };

                await _store.EnsureAsync(_paths.Layers, layer, freshUrl, reporting, cancellationToken).ConfigureAwait(false);
                finished += layer.SizeBytes;
            }

            // The layers that were present need no link; a layer that was just fetched does, so a bundle with nothing missing never calls the route.
            _verified[(role, version)] = manifest;
            _ensuredAt[key] = _clock.UtcNow;
            RecordListed(role, manifest);
            _links.TryRemove((role, version), out _);
        }
        finally
        {
            if (gateHeld)
            {
                gate.Release();
            }

            _fetching.AddOrUpdate(key, 0, (_, count) => Math.Max(0, count - 1));
        }

        // The sweep runs after the per-bundle gate is released, and only when this call downloaded at least one layer.
        if (downloaded)
        {
            await TrySweepAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs one sweep if the sweep gate is free; a sweep that finds it busy is skipped, and the next download sweeps. A sweep never fails a
    /// download: an exception other than cancellation is swallowed, and a cancelled token's <see cref="OperationCanceledException"/> is ignored.
    /// </summary>
    private async Task TrySweepAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _sweeping, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await SweepAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A cancelled download token must not leave an exception from the sweep.
        }
        catch (Exception)
        {
            // A sweep never fails a download.
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }

    /// <summary>
    /// One sweep pass: builds the sets the store needs — the digests every configured role's record lists, the digests of the manifests a run
    /// holds or a fetch is reading, and the digests ensured within the last seven days — and asks the store to sweep. The pass is skipped entirely
    /// when any configured role has neither a record nor a manifest: knowledge of the manifests is incomplete, so deleting by digest would be a guess.
    /// </summary>
    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        // Listed is only what the machine keeps as current: per role the latest verified version, or (after a restart, before anything was
        // verified) the role's record on disk. An older version is not listed: it falls to the grace window, then to oldest-first deletion when the
        // cache is over its limit, and then to deletion as unlisted. A version a run or a fetch holds is protected through inUse, not listed.
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in Roles)
        {
            // A role with neither a latest verified manifest nor a record is unknown: a manifest that was only read (a presence check) says
            // nothing about which version the machine runs, so it never counts as an empty list.
            if (_latest.TryGetValue(role, out var latest))
            {
                AddLayers(listed, latest);
            }
            else if (GetRecord(role) is { } record)
            {
                foreach (var digest in record)
                {
                    listed.Add(digest);
                }
            }
            else
            {
                return; // knowledge of the manifests is incomplete: deleting by digest would be a guess
            }
        }

        var inUse = InUseDigests();
        var grace = GraceDigests();
        // Just before a layer is deleted the in-use set is read again: a run or a fetch that started since this pass began keeps its layers.
        var result = await _store.SweepAsync(
            _paths.Layers, listed, inUse, grace, _cacheMaxBytes, cancellationToken, digest => InUseDigests().Contains(digest)).ConfigureAwait(false);
        if (_cacheMaxBytes > 0 && result.RemainingBytes > _cacheMaxBytes)
        {
            CacheOverLimit?.Invoke(result.RemainingBytes, _cacheMaxBytes);
        }
    }

    private HashSet<string> InUseDigests()
    {
        var inUse = new HashSet<string>(StringComparer.Ordinal);
        AddInUse(inUse, _inUse);
        AddInUse(inUse, _fetching);
        return inUse;
    }

    private static void AddLayers(HashSet<string> digests, BundleManifest manifest)
    {
        foreach (var layer in manifest.Layers)
        {
            digests.Add(layer.Sha256);
        }
    }

    /// <summary>
    /// The digests of every bundle whose fetch started within the last seven days, finished or not: a layer a failed or interrupted fetch completed is
    /// kept for the week, so the next try finds it. Taken from the manifests read (a fetch reads its manifest before it downloads).
    /// </summary>
    private HashSet<string> GraceDigests()
    {
        var grace = new HashSet<string>(StringComparer.Ordinal);
        var now = _clock.UtcNow;
        foreach (var (key, manifest) in _manifests)
        {
            if (_ensuredAt.TryGetValue(key, out var at) && now - at < LayerGrace)
            {
                AddLayers(grace, manifest);
            }
        }

        return grace;
    }

    /// <summary>Whether every layer of the manifest is still on disk: the sweep (or a person) may have removed one since the bundle was verified.</summary>
    private bool AllPresent(BundleManifest manifest) => manifest.Layers.All(l => LayerStore.IsPresent(_paths.Layers, l));

    /// <summary>The digests of the manifests of every (role, version) the counter shows as active, from the verified manifests already read.</summary>
    private void AddInUse(HashSet<string> inUse, ConcurrentDictionary<(string Role, string Version), int> counters)
    {
        foreach (var key in counters.Keys)
        {
            if (counters.TryGetValue(key, out var count) && count > 0 && _manifests.TryGetValue(key, out var manifest))
            {
                foreach (var layer in manifest.Layers)
                {
                    inUse.Add(layer.Sha256);
                }
            }
        }
    }

    /// <summary>The latest listed-layers record for a role: from memory, or read from disk the first time it is needed (null when there is none).</summary>
    private IReadOnlyList<string>? GetRecord(string role)
    {
        if (_records.TryGetValue(role, out var digests))
        {
            return digests;
        }

        var record = LayerStore.ReadListedRecord(_paths.Layers, role);
        if (record is null)
        {
            return null;
        }

        _records[role] = record.Digests;
        return record.Digests;
    }

    /// <summary>
    /// Records the layers a role lists, in memory and (for a safe role name) on disk, so a restart knows what to keep. The record is the layers
    /// of the manifest just verified plus the layers of the role's previous record that are still in the grace window (a bundle of this role fetched
    /// within the last week), so fetching an older version again (a rollback) never drops the newer one's layers from the record. A previous
    /// layer that is no longer in grace falls out the next time a bundle of the role is recorded.
    /// </summary>
    private void RecordListed(string role, BundleManifest manifest)
    {
        _latest[role] = manifest;
        var digests = manifest.Layers.Select(l => l.Sha256).ToList();
        if (GetRecord(role) is { } previous)
        {
            var grace = GraceDigests();
            foreach (var digest in previous)
            {
                if (grace.Contains(digest) && !digests.Contains(digest, StringComparer.Ordinal))
                {
                    digests.Add(digest);
                }
            }
        }

        if (_records.TryGetValue(role, out var current) && current.SequenceEqual(digests, StringComparer.Ordinal))
        {
            return;
        }

        _records[role] = digests;
        LayerStore.WriteListedRecord(_paths.Layers, role, manifest.Version, digests);
    }

    private void ReleaseInUse((string Role, string Version) key)
    {
        _inUse.AddOrUpdate(key, 0, (_, count) => Math.Max(0, count - 1));
    }

    /// <summary>The verified manifest of a role at a version, from the route the first time and from memory after. The links that fetched it come back too, for the first download.</summary>
    private async Task<(BundleManifest Manifest, BundleLinks? Links)> GetManifestAsync(string role, string version, CancellationToken cancellationToken)
    {
        var gate = _manifestGates.GetOrAdd((role, version), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_manifests.TryGetValue((role, version), out var known))
            {
                return (known, null);
            }

            var links = await _bundles.GetBundleAsync(role, _platform, cancellationToken).ConfigureAwait(false);
            if (links is null)
            {
                // Not published yet: a plain error so the loop retries, not a verification failure.
                throw new RuntimeNotAvailableException($"no bundle is published for {role} on {_platform}");
            }

            if (!string.Equals(links.Version, version, StringComparison.Ordinal))
            {
                throw new BundleInvalidException("the bundle the server lists is not the version the assignment asked for");
            }

            byte[] manifestBytes, signature;
            try
            {
                manifestBytes = await DownloadSmallAsync(links.Manifest.Url, MaxManifestBytes, cancellationToken).ConfigureAwait(false);
                signature = await DownloadSmallAsync(links.Signature.Url, MaxSignatureBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (LinkExpiredException)
            {
                // A link that was valid has expired: the route is asked again for fresh ones, once.
                links = await _bundles.GetBundleAsync(role, _platform, cancellationToken).ConfigureAwait(false)
                    ?? throw new BundleInvalidException("the bundle links could not be renewed");
                manifestBytes = await DownloadSmallAsync(links.Manifest.Url, MaxManifestBytes, cancellationToken).ConfigureAwait(false);
                signature = await DownloadSmallAsync(links.Signature.Url, MaxSignatureBytes, cancellationToken).ConfigureAwait(false);
            }

            var manifest = _verifier.Verify(
                manifestBytes, signature, links.ManifestSha256, role, version, _platform);
            if (!string.Equals(manifest.Version, version, StringComparison.Ordinal))
            {
                throw new BundleInvalidException("the manifest is not the version the assignment asked for");
            }

            _manifests[(role, version)] = manifest;
            return (manifest, links);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IRunningProcess> StartAsync(Assignment assignment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var bundleKey = (assignment.Runtime.Role, assignment.Runtime.Version);
        if (!_verified.ContainsKey(bundleKey))
        {
            throw new InvalidOperationException("the bundle for this assignment is not present");
        }

        var attemptId = assignment.AttemptId;
        if (!AttemptId().IsMatch(attemptId))
        {
            throw new BundleInvalidException("the attempt id is not a safe folder name");
        }

        var runFolder = Path.Combine(_paths.Runs, attemptId);
        // A run in flight keeps its layers: the sweep never deletes a digest a run holds, however old its manifest is. The count goes up before the
        // layers are checked and down exactly once when its process is disposed (or as the start fails, below).
        var inUseKey = bundleKey;
        _inUse.AddOrUpdate(inUseKey, 1, (_, count) => count + 1);
        try
        {
            // A layer a sweep deleted since the bundle was verified is fetched again before the run uses it.
            if (!_verified.TryGetValue(bundleKey, out var manifest) || !AllPresent(manifest))
            {
                await FetchAsync(assignment.Runtime.Role, assignment.Runtime.Version, null, cancellationToken).ConfigureAwait(false);
                manifest = _verified.TryGetValue(bundleKey, out var again)
                    ? again
                    : throw new InvalidOperationException("the bundle for this assignment is not present");
            }

            // A retry of the same attempt, or a crash that left its folder, starts from nothing: the folder is the connector's own and holds only
            // what an earlier start of this attempt wrote (the first real run failed its retry with "the destination of a layer must be a new folder").
            DeleteFolderQuietly(runFolder);
            Directory.CreateDirectory(runFolder);
            Directory.CreateDirectory(Path.Combine(runFolder, "tmp"));
            var codeLayer = manifest.Layers.Single(l => l.Kind == LayerKinds.Code);
            byte[]? key = null;
            try
            {
                key = CodeLayer.ParseKey(assignment.Runtime.BundleKey.Reveal());
                var file = File.ReadAllBytes(Path.Combine(_paths.Layers, codeLayer.Sha256 + ".fcl"));
                var plain = CodeLayer.Decrypt(file, key, manifest.Role, manifest.Version, manifest.Platform);
                CryptographicOperations.ZeroMemory(file);
                await using (var stream = new MemoryStream(plain))
                {
                    await LayerExtractor.ExtractAsync(stream, Path.Combine(runFolder, "code"), codeLayer.SizeBytes * 100, cancellationToken)
                        .ConfigureAwait(false);
                }

                CryptographicOperations.ZeroMemory(plain);
            }
            finally
            {
                // The key and the decrypted bytes are not kept after the unpack.
                if (key is not null)
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }

            var baseLayer = manifest.Layers.Single(l => l.Kind == LayerKinds.Base);
            var roleLayer = manifest.Layers.Single(l => l.Kind == LayerKinds.Role);
            var paths = new LaunchPaths(
                RunFolder: runFolder,
                CodeFolder: Path.Combine(runFolder, "code"),
                BaseLayerFolder: LayerStore.FolderFor(_paths.Layers, baseLayer.Sha256),
                RoleLayerFolder: LayerStore.FolderFor(_paths.Layers, roleLayer.Sha256),
                CacheFolder: _paths.RoleCache(assignment.Runtime.Role),
                ModelFolder: _paths.RoleModels(assignment.Runtime.Role));
            if (_runnerAccess is not null && !_runnerAccess.GrantWeights(Path.Combine(paths.ModelFolder, "weights")))
            {
                RunnerAccessFailed?.Invoke(1);
            }

            // the worker fetches the base weights there for the runner to read
            var spec = WorkerLauncher.Build(assignment, manifest, paths, new LaunchEnvironment(_platform, _proxy, null));
            spec = spec with { MemoryLimitMb = MemoryLimitFor(spec.MemoryLimitMb, _installedRamMb()) };
            var process = _sandbox.Start(spec);
            return new RunProcess(process, runFolder, () => ReleaseInUse(inUseKey));
        }
        catch
        {
            // A run that did not start leaves nothing behind, decrypted code included, and gives its in-flight count back.
            DeleteFolderQuietly(runFolder);
            ReleaseInUse(inUseKey);
            throw;
        }
    }

    /// <summary>
    /// What the server names as a run's memory is the least the workload needs (a figure for choosing a machine), not a ceiling. The sandbox lets a run
    /// use half as much again as the number it is given, so a worker that needed more than that for a long video was killed (the first 500-frame
    /// run died loading its frames). The cap is raised so that the sandbox allows about three quarters of the machine's memory, and never lowered.
    /// </summary>
    internal static int MemoryLimitFor(int requestedMb, long installedRamMb)
    {
        const double sandboxHeadroom = 1.5;
        const double shareOfTheMachine = 0.75;
        var ceiling = (long)(installedRamMb * shareOfTheMachine / sandboxHeadroom);
        return (int)Math.Min(int.MaxValue, Math.Max(requestedMb, ceiling));
    }

    private async Task<byte[]> DownloadSmallAsync(string url, int maxBytes, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // A 403 or 401 on a link that was valid is an expiry: a fresh answer of the route is asked for.
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                throw new LinkExpiredException();
            }

            throw new BundleInvalidException("the manifest or its signature could not be downloaded");
        }

        if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
        {
            throw new BundleInvalidException("the manifest or its signature is too large");
        }

        var buffer = new byte[maxBytes + 1];
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new BundleInvalidException("the manifest or its signature is too large");
            }
        }

        return buffer.AsSpan(0, total).ToArray();
    }

    private sealed class RunProcess : IRunningProcess
    {
        private readonly IRunningProcess _process;
        private readonly string _runFolder;
        private readonly Action? _release;
        private int _released;

        public RunProcess(IRunningProcess process, string runFolder, Action? release)
        {
            _process = process;
            _runFolder = runFolder;
            _release = release;
        }

        public Task<ProcessExit> WaitAsync(CancellationToken cancellationToken) => _process.WaitAsync(cancellationToken);

        public void KillTree() => _process.KillTree();

        public async ValueTask DisposeAsync()
        {
            await _process.DisposeAsync().ConfigureAwait(false);
            // The run folder, decrypted code included, is deleted whatever the exit (04 section 4).
            DeleteFolderQuietly(_runFolder);
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _release?.Invoke();
            }
        }
    }

    private static void DeleteFolderQuietly(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A signed link that was valid has expired; the route is asked again for fresh links.</summary>
    private sealed class LinkExpiredException : Exception;

    /// <summary>Reports at once on the caller's context, so the bytes a layer has put on disk reach the progress without a post.</summary>
    private sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>The clock the downloader's retries use when a test does not inject one.</summary>
    private sealed class RealClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
    }
}
