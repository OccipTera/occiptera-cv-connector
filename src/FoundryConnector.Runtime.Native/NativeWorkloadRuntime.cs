using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FoundryConnector.Api;
using FoundryConnector.Bundles;
using FoundryConnector.Platform;

namespace FoundryConnector.Runtime.Native;

/// <summary>
/// The native runtime (04 sections 4 and 6, design 10): it gets a bundle's links from the API, downloads the layers the machine does
/// not hold (resumable, in ranges, in parallel), verifies and unpacks them once, and starts the worker for an assignment from the
/// verified manifest. The manifest is verified before anything in it is believed, and a manifest whose version differs from the one
/// asked for is refused even though it is signed.
/// </summary>
public sealed partial class NativeWorkloadRuntime : IWorkloadRuntime
{
    private const int MaxManifestBytes = 256 * 1024;
    private const int MaxSignatureBytes = 1024;

    private readonly IBundleSource _bundles;
    private readonly HttpClient _http;
    private readonly ManifestVerifier _verifier;
    private readonly LayerStore _store;
    private readonly IPaths _paths;
    private readonly IProcessSandbox _sandbox;
    private readonly string _platform;
    private readonly string? _proxy;
    private readonly Func<long> _installedRamMb;

    private readonly ConcurrentDictionary<(string Role, string Version), BundleManifest> _verified = new();
    private readonly ConcurrentDictionary<(string Role, string Version), SemaphoreSlim> _ensuring = new();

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
        Func<long>? installedRamMb = null)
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
        _store = new LayerStore(new LayerDownloader(http, clock ?? new RealClock(), maxParallelRanges));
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

    public async Task EnsureBundleAsync(string role, string version, IProgress<Preparing>? progress, CancellationToken cancellationToken)
    {
        var gate = _ensuring.GetOrAdd((role, version), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_verified.ContainsKey((role, version)))
            {
                return; // a simultaneous call already made the bundle present
            }

            var links = await _bundles.GetBundleAsync(role, _platform, cancellationToken).ConfigureAwait(false);
            if (links is null)
            {
                // Not published yet: a plain error so the loop retries, not a verification failure.
                throw new InvalidOperationException($"no bundle is published for {role} on {_platform}");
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

            var total = manifest.Layers.Sum(l => l.SizeBytes);
            var done = 0L;
            var reportedMb = -1;

            foreach (var layer in manifest.Layers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IProgress<long>? reporting = null;
                if (layer.Kind != LayerKinds.Code)
                {
                    // Progress is over the layers that are actually downloaded: a layer that is already present costs nothing.
                    var layerStart = done;
                    reporting = new DirectProgress(bytes =>
                    {
                        done = layerStart + bytes;
                        var mb = (int)(done >> 20);
                        if (mb != reportedMb)
                        {
                            reportedMb = mb;
                            progress?.Report(new Preparing(role, version, mb, (int)(total >> 20)));
                        }
                    });
                }

                // The first link is the one the route already gave; a fresh answer is asked for only when one expires.
                var firstUrl = true;
                Func<Task<string>> freshUrl = async () =>
                {
                    if (firstUrl)
                    {
                        firstUrl = false;
                        return links.Layers.Single(l => string.Equals(l.Sha256, layer.Sha256, StringComparison.Ordinal)).Url;
                    }

                    links = await _bundles.GetBundleAsync(role, _platform, cancellationToken).ConfigureAwait(false)
                        ?? throw new BundleInvalidException("the bundle links could not be renewed");
                    return links.Layers.Single(l => string.Equals(l.Sha256, layer.Sha256, StringComparison.Ordinal)).Url;
                };

                await _store.EnsureAsync(_paths.Layers, layer, freshUrl, reporting, cancellationToken).ConfigureAwait(false);
            }

            _verified[(role, version)] = manifest;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IRunningProcess> StartAsync(Assignment assignment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var manifest = _verified.TryGetValue((assignment.Runtime.Role, assignment.Runtime.Version), out var verified)
            ? verified
            : throw new InvalidOperationException("the bundle for this assignment is not present");

        var attemptId = assignment.AttemptId;
        if (!AttemptId().IsMatch(attemptId))
        {
            throw new BundleInvalidException("the attempt id is not a safe folder name");
        }

        var runFolder = Path.Combine(_paths.Runs, attemptId);
        // A retry of the same attempt, or a crash that left its folder, starts from nothing: the folder is the connector's own and holds only
        // what an earlier start of this attempt wrote (the first real run failed its retry with "the destination of a layer must be a new folder").
        DeleteFolderQuietly(runFolder);
        Directory.CreateDirectory(runFolder);
        Directory.CreateDirectory(Path.Combine(runFolder, "tmp"));
        try
        {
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
            var spec = WorkerLauncher.Build(assignment, manifest, paths, new LaunchEnvironment(_platform, _proxy, null));
            spec = spec with { MemoryLimitMb = MemoryLimitFor(spec.MemoryLimitMb, _installedRamMb()) };
            var process = _sandbox.Start(spec);
            return new RunProcess(process, runFolder);
        }
        catch
        {
            // A run that did not start leaves nothing behind, decrypted code included.
            DeleteFolderQuietly(runFolder);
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

        public RunProcess(IRunningProcess process, string runFolder)
        {
            _process = process;
            _runFolder = runFolder;
        }

        public Task<ProcessExit> WaitAsync(CancellationToken cancellationToken) => _process.WaitAsync(cancellationToken);

        public void KillTree() => _process.KillTree();

        public async ValueTask DisposeAsync()
        {
            await _process.DisposeAsync().ConfigureAwait(false);
            // The run folder, decrypted code included, is deleted whatever the exit (04 section 4).
            DeleteFolderQuietly(_runFolder);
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
    private sealed class DirectProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    /// <summary>The clock the downloader's retries use when a test does not inject one.</summary>
    private sealed class RealClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
    }
}
