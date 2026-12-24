using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using OccipLab.Connector.Api;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// The download manager over the real native runtime and the fixture bundle (a signed manifest, three tiny layers), with a fake bundle source and a fake blob
/// host that serves ranges: Missing, Downloading, Paused, Downloading again and Ready, with the bytes counted at the host.
/// </summary>
public sealed class RuntimeDownloadsEndToEndTests : IDisposable
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bundle");

    private readonly string _data = Path.Combine(Path.GetTempPath(), "fc-downloads-" + Guid.NewGuid().ToString("N"));
    private readonly FakePaths _paths;
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeBundleSource _source = new();
    private readonly BlobHost _blob = new();
    private readonly NativeWorkloadRuntime _runtime;
    private readonly RuntimeDownloads _downloads;

    public RuntimeDownloadsEndToEndTests()
    {
        _paths = new FakePaths(_data);
        Directory.CreateDirectory(_data);
        foreach (var file in new[] { "manifest.json", "manifest.sig", "base.tar.gz", "tracking.tar.gz", "code.fcl" })
        {
            _blob.Files["/" + file] = File.ReadAllBytes(Path.Combine(Fixture, file));
        }

        _source.Links = Links();
        // 32-byte ranges, one at a time: the 240-byte layers take several slices, so a pause can land in the middle of one.
        _runtime = new NativeWorkloadRuntime(
            _source, new HttpClient(_blob),
            [Convert.FromBase64String(File.ReadAllText(Path.Combine(Fixture, "public-key.b64")))],
            _paths, new NoSandbox(), "win-x64", ["tracking"], maxParallelRanges: 1, clock: new FakeClock { AutoAdvance = true }, rangeBytes: 32);
        _downloads = new RuntimeDownloads(_runtime, _clock, _paths.Layers, _ => long.MaxValue, ["tracking"]);
    }

    public void Dispose()
    {
        _downloads.Dispose();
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

    private RuntimeStatus Status() => _downloads.GetStatuses().Single();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the condition did not hold in time");
            }

            await Task.Delay(5);
        }
    }

    private static readonly string[] LayerFiles = ["base.tar.gz", "tracking.tar.gz", "code.fcl"];

    private static long LayerBytes => LayerFiles
        .Sum(f => new FileInfo(Path.Combine(Fixture, f)).Length);

    [Fact]
    public async Task Missing_to_downloading_to_ready_with_progress_and_a_speed_and_the_runtime_then_starts_without_another_download()
    {
        _downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.2.0" });
        await _downloads.WaitForChecksAsync();
        Assert.Equal((RuntimePhase.Missing, LayerBytes), (Status().Phase, Status().MissingBytes));
        Assert.Equal(LayerBytes, Status().TotalBytes);
        Assert.Equal(0, Status().DoneBytes);
        Assert.Single(_source.Requests); // the manifest is verified once, here, and never again

        // Statuses are recorded each time a range is served, not by a timed poll: a poll can miss the short Downloading window on a
        // loaded or differently scheduled machine. By the time a later range is asked for, earlier ranges have been counted.
        var seen = new System.Collections.Concurrent.ConcurrentQueue<RuntimeStatus>();
        _blob.OnRange = (path, _) =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(100)); // each 32-byte range takes a tenth of a second on the injected clock
            seen.Enqueue(Status());
            return Task.CompletedTask;
        };
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status().Phase == RuntimePhase.Ready);
        seen.Enqueue(Status());

        var ready = Status();
        Assert.Equal((LayerBytes, LayerBytes, 0L), (ready.DoneBytes, ready.TotalBytes, ready.MissingBytes));
        Assert.Contains(seen, s => s.Phase == RuntimePhase.Downloading && s.DoneBytes > 0 && s.DoneBytes < s.TotalBytes);
        Assert.Contains(seen, s => s.BytesPerSecond > 0);
        Assert.Single(_blob.Requests, r => r == "/manifest.json"); // the manifest was fetched and verified once, at the check
        AssertX.NoFiles(_paths.Layers, "*.part");
        AssertX.NoFiles(_paths.Layers, "*.part.ok");

        // The job that comes next finds it ready and downloads nothing.
        var requests = _blob.Requests.Count;
        await _downloads.EnsureForRunAsync("tracking", "1.2.0", "01J1ATTEMPT", "tracking.run", CancellationToken.None);
        Assert.Equal(requests, _blob.Requests.Count);
    }

    [Fact]
    public async Task Pause_keeps_the_part_and_its_checkpoint_and_resume_fetches_only_the_bytes_after_the_checkpoint()
    {
        _downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.2.0" });
        await _downloads.WaitForChecksAsync();
        var roleSize = new FileInfo(Path.Combine(Fixture, "tracking.tar.gz")).Length;
        // The role layer stops being served after three ranges (96 bytes): the download waits there until the person pauses it.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _blob.OnRange = async (path, start) =>
        {
            if (path == "/tracking.tar.gz" && start >= 96)
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, _blob.RequestAborted);
            }
        };

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await held.Task;
        await _downloads.PauseAsync("tracking", CancellationToken.None);

        var paused = Status();
        Assert.Equal(RuntimePhase.Paused, paused.Phase);
        Assert.True(paused.DoneBytes > 0 && paused.DoneBytes < LayerBytes);
        var part = Path.Combine(_paths.Layers, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Fixture, "tracking.tar.gz")))) + ".part");
        var checkpoint = LayerDownloader.ReadCheckpoint(part);
        Assert.Equal(96L, checkpoint); // three ranges of 32 bytes were contiguous
        Assert.Equal(96L, new FileInfo(part).Length); // and nothing past them is kept

        // Resume: every range asked for after this starts at or after the checkpoint, and no finished layer is asked for again.
        _blob.OnRange = (_, _) => Task.CompletedTask;
        var before = _blob.Ranges.Count;
        var apiCalls = _source.Requests.Count;
        await _downloads.ResumeAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status().Phase == RuntimePhase.Ready);
        Assert.Equal(apiCalls, _source.Requests.Count); // the links of the first request are still good: a resume does not depend on the server answering again

        var after = _blob.Ranges.Skip(before).ToList();
        Assert.DoesNotContain(after, r => r.Path == "/base.tar.gz");
        Assert.DoesNotContain(after, r => r.Path == "/manifest.json");
        Assert.All(after.Where(r => r.Path == "/tracking.tar.gz"), r => Assert.True(r.Start >= 96));
        var remaining = (roleSize - 96) + new FileInfo(Path.Combine(Fixture, "code.fcl")).Length;
        Assert.Equal(remaining, after.Sum(r => r.Finish - r.Start + 1));
        Assert.Single(_blob.Requests, r => r == "/manifest.json");
        AssertX.NoFiles(_paths.Layers, "*.part*");
    }

    [Fact]
    public async Task A_restart_between_pause_and_resume_keeps_the_checkpointed_part_and_the_new_service_resumes_from_it()
    {
        _downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.2.0" });
        await _downloads.WaitForChecksAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _blob.OnRange = async (path, start) =>
        {
            if (path == "/tracking.tar.gz" && start >= 64)
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, _blob.RequestAborted);
            }
        };
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await held.Task;
        await _downloads.PauseAsync("tracking", CancellationToken.None);

        _runtime.CleanUpAfterCrash(); // what the service does at start-up

        var fresh = new NativeWorkloadRuntime(
            _source, new HttpClient(_blob),
            [Convert.FromBase64String(File.ReadAllText(Path.Combine(Fixture, "public-key.b64")))],
            _paths, new NoSandbox(), "win-x64", ["tracking"], maxParallelRanges: 1, clock: new FakeClock { AutoAdvance = true }, rangeBytes: 32);
        using var restarted = new RuntimeDownloads(fresh, _clock, _paths.Layers, _ => long.MaxValue, ["tracking"]);
        restarted.Expect(new Dictionary<string, string> { ["tracking"] = "1.2.0" });
        await restarted.WaitForChecksAsync();

        var status = restarted.GetStatuses().Single();
        Assert.Equal(RuntimePhase.Missing, status.Phase);
        Assert.True(status.DoneBytes >= 64, "the bytes the checkpoint vouches for are counted");
        _blob.OnRange = (_, _) => Task.CompletedTask;
        var before = _blob.Ranges.Count;
        await restarted.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsyncOn(restarted, RuntimePhase.Ready);
        Assert.All(_blob.Ranges.Skip(before).Where(r => r.Path == "/tracking.tar.gz"), r => Assert.True(r.Start >= 64));
    }

    [Fact]
    public async Task A_failed_request_for_links_shows_its_cause_and_the_retry_succeeds()
    {
        _downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.2.0" });
        await _downloads.WaitForChecksAsync();
        _source.Error = new ConnectorApiException(503, "api.unavailable", "unavailable");

        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status().Phase == RuntimePhase.Failed);
        Assert.Contains("did not answer", Status().Problem, StringComparison.Ordinal);

        _source.Error = null;
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await WaitUntilAsync(() => Status().Phase == RuntimePhase.Ready);
    }

    private static async Task WaitUntilAsyncOn(RuntimeDownloads downloads, RuntimePhase phase) =>
        await WaitUntilAsync(() => downloads.GetStatuses().Single().Phase == phase);

    [Fact]
    public async Task Stop_deletes_the_unfinished_part_and_the_checkpoint_and_keeps_the_layers_that_are_finished()
    {
        _downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.2.0" });
        await _downloads.WaitForChecksAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _blob.OnRange = async (path, start) =>
        {
            if (path == "/tracking.tar.gz" && start >= 64)
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, _blob.RequestAborted);
            }
        };
        await _downloads.DownloadAsync("tracking", CancellationToken.None);
        await held.Task;

        await _downloads.StopAsync("tracking", CancellationToken.None);

        AssertX.NoFiles(_paths.Layers, "*.part*");
        var status = Status();
        Assert.Equal(RuntimePhase.Missing, status.Phase);
        // The base layer was finished before the role layer began: it stays, and what is still missing is the other two.
        Assert.True(Directory.Exists(Path.Combine(_paths.Layers, "5c9863f229e7")));
        Assert.Equal(LayerBytes - new FileInfo(Path.Combine(Fixture, "base.tar.gz")).Length, status.MissingBytes);
    }

    [Fact]
    public async Task A_tampered_part_is_still_refused_by_its_digest_and_deleted_through_the_manager()
    {
        _downloads.Expect(new Dictionary<string, string> { ["tracking"] = "1.2.0" });
        await _downloads.WaitForChecksAsync();
        // A part with a checkpoint that claims the whole layer, holding other bytes.
        var baseBytes = File.ReadAllBytes(Path.Combine(Fixture, "base.tar.gz"));
        var part = Path.Combine(_paths.Layers, Convert.ToHexStringLower(SHA256.HashData(baseBytes)) + ".part");
        Directory.CreateDirectory(_paths.Layers);
        await File.WriteAllBytesAsync(part, RandomNumberGenerator.GetBytes(baseBytes.Length));
        LayerDownloader.WriteCheckpoint(part, baseBytes.Length);
        await Assert.ThrowsAsync<OccipLab.Connector.Bundles.BundleInvalidException>(
            () => _downloads.EnsureForRunAsync("tracking", "1.2.0", "01J1ATTEMPT", "tracking.run", CancellationToken.None));

        Assert.False(File.Exists(part));
        Assert.False(File.Exists(part + ".ok"));
        Assert.Equal(RuntimePhase.Failed, Status().Phase);
        Assert.Contains("safety check", Status().Problem, StringComparison.Ordinal);
    }

    /// <summary>A blob host that serves the fixture files with ranges, records every one, and lets a test hold a range back.</summary>
    private sealed class BlobHost : HttpMessageHandler
    {
        private readonly CancellationTokenSource _aborted = new();

        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public List<(string Path, long Start, long Finish)> Ranges { get; } = [];

        public List<string> Requests { get; } = [];

        public Func<string, long, Task> OnRange { get; set; } = (_, _) => Task.CompletedTask;

        /// <summary>Fires when the host is disposed: a held range ends with it.</summary>
        public CancellationToken RequestAborted => _aborted.Token;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Requests)
            {
                Requests.Add(path);
            }

            if (!Files.TryGetValue(path, out var bytes))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Headers.Range?.Ranges.FirstOrDefault() is not { } range)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }

            var start = range.From!.Value;
            var end = Math.Min(range.To ?? bytes.Length - 1L, bytes.Length - 1L);
            lock (Ranges)
            {
                Ranges.Add((path, start, end));
            }

            // A held range ends when the caller cancels its request (a pause): the hook waits on the host's token, so the caller's cancel is observed here.
            var hook = OnRange(path, start);
            await Task.WhenAny(hook, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await hook.ConfigureAwait(false);

            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes.AsSpan((int)start, (int)(end + 1 - start)).ToArray()),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _aborted.Cancel();
                _aborted.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class NoSandbox : IProcessSandbox
    {
        public IRunningProcess Start(ProcessSpec spec) => throw new NotSupportedException("no worker is started in these tests");
    }
}
