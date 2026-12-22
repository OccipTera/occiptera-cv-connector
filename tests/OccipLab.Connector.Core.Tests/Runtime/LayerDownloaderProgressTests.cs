using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// A blob host whose answers a test can stall part of the way: a range starting at a given byte sends its first bytes, then waits for the
/// test to release it (or for the request to be cancelled), like a slow connection.
/// </summary>
internal sealed class GatedRangeHandler : HttpMessageHandler
{
    private readonly ConcurrentDictionary<long, (int After, TaskCompletionSource Gate)> _gates = new();
    private readonly ConcurrentQueue<long> _starts = new();

    public byte[] Content { get; set; } = [];

    /// <summary>The first byte of every range asked for, in order.</summary>
    public IReadOnlyCollection<long> Starts => _starts;

    /// <summary>The range starting at <paramref name="start"/> sends <paramref name="after"/> bytes and then waits; the returned source releases it.</summary>
    public TaskCompletionSource Hold(long start, int after)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _gates[start] = (after, gate);
        return gate;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var range = request.Headers.Range!.Ranges.First();
        var start = range.From!.Value;
        var end = Math.Min(range.To ?? Content.Length - 1L, Content.Length - 1L);
        _starts.Enqueue(start);
        var body = Content.AsSpan((int)start, (int)(end + 1 - start)).ToArray();
        var stream = _gates.TryGetValue(start, out var held) ? new GatedStream(body, held.After, held.Gate.Task) : new GatedStream(body, body.Length, Task.CompletedTask);
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, Content.Length);
        return Task.FromResult(response);
    }

    private sealed class GatedStream(byte[] data, int after, Task gate) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var limit = _position < after ? after : data.Length;
            if (_position >= after)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var count = Math.Min(Math.Min(buffer.Length, limit - _position), data.Length - _position);
            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>What the window reports while bytes arrive, and what a pause keeps (design 25 section 4.6; bugs #60, #61, #64).</summary>
public sealed class LayerDownloaderProgressTests : IDisposable
{
    private const string Url = "https://blob.example.com/layer?sig=one";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-progress-" + Guid.NewGuid().ToString("N"));
    private readonly GatedRangeHandler _handler = new();
    private readonly FakeClock _clock = new() { AutoAdvance = true };

    public LayerDownloaderProgressTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private LayerDownloader Downloader(int parallel, int range) => new(new HttpClient(_handler), _clock, parallel, range);

    private static BundleLayer LayerOf(byte[] content) =>
        new("base", "base", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);

    private string Part(string name) => Path.Combine(_folder, name);

    [Fact]
    public async Task Progress_is_reported_while_a_range_is_still_being_received()
    {
        var content = RandomNumberGenerator.GetBytes(3000);
        _handler.Content = content;
        var gate = _handler.Hold(0, after: 1500);
        var midRange = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        var download = Downloader(parallel: 1, range: 3000).DownloadAsync(Part("mid.part"), LayerOf(content), () => Task.FromResult(Url),
            new Callback(value =>
            {
                if (value is > 0 and < 3000)
                {
                    midRange.TrySetResult(value);
                }
            }), CancellationToken.None);

        // Before the fix nothing was reported until the whole range had been written.
        Assert.Equal(1500, await midRange.Task.WaitAsync(Patience));
        gate.SetResult();
        await download.WaitAsync(Patience);
        Assert.Equal(content, File.ReadAllBytes(Part("mid.part")));
    }

    [Fact]
    public async Task A_slow_range_does_not_hold_back_the_next_ones()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        _handler.Content = content;
        var gate = _handler.Hold(0, after: 0); // the first range stalls at once

        var download = Downloader(parallel: 2, range: 1000).DownloadAsync(Part("slow.part"), LayerOf(content), () => Task.FromResult(Url),
            null, CancellationToken.None);

        // With the first range stuck, the second connection keeps going through the layer; before the fix it stopped after its own slice.
        await WaitUntilAsync(() => _handler.Starts.Contains(5000));
        Assert.False(download.IsCompleted);
        gate.SetResult();
        await download.WaitAsync(Patience);
        Assert.Equal(content, File.ReadAllBytes(Part("slow.part")));
    }

    [Fact]
    public async Task Progress_never_exceeds_the_bytes_received_and_ends_at_the_whole_layer()
    {
        var content = RandomNumberGenerator.GetBytes(20_000);
        _handler.Content = content;
        var reports = new ConcurrentQueue<long>();

        await Downloader(parallel: 4, range: 1000).DownloadAsync(Part("count.part"), LayerOf(content), () => Task.FromResult(Url),
            new Callback(reports.Enqueue), CancellationToken.None);

        Assert.NotEmpty(reports);
        Assert.All(reports, value => Assert.InRange(value, 0, content.Length));
        Assert.Equal(content.Length, reports.Last());
        Assert.Equal(reports.OrderBy(v => v), reports); // never goes backwards without a retry
    }

    [Fact]
    public async Task Pause_keeps_the_contiguous_bytes_of_the_range_in_flight()
    {
        var content = RandomNumberGenerator.GetBytes(3000);
        _handler.Content = content;
        _handler.Hold(0, after: 1500); // never released: the pause ends it
        var part = Part("pause.part");
        using var cancel = new CancellationTokenSource();

        var error = await Record.ExceptionAsync(() => Downloader(parallel: 1, range: 3000).DownloadAsync(part, LayerOf(content),
            () => Task.FromResult(Url), new Callback(value =>
            {
                if (value >= 1500)
                {
                    cancel.Cancel();
                }
            }), cancel.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        // What the range had written is kept, not just whole ranges: before the fix a pause in the first range lost everything.
        Assert.Equal(1500, LayerDownloader.ReadCheckpoint(part));
        Assert.Equal(content.AsSpan(0, 1500).ToArray(), File.ReadAllBytes(part));

        var resumed = new GatedRangeHandler { Content = content };
        await new LayerDownloader(new HttpClient(resumed), _clock, 1, 3000).DownloadAsync(
            part, LayerOf(content), () => Task.FromResult(Url), null, CancellationToken.None);
        Assert.Equal([1500L], resumed.Starts);
        Assert.Equal(content, File.ReadAllBytes(part));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "the condition was not met in time");
            await Task.Delay(10);
        }
    }

    private sealed class Callback(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
