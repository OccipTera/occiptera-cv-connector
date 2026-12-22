using System.Net;
using System.Security.Cryptography;
using System.Text;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// A blob host a test controls: it serves one byte array, honours Range headers (or not, when a test says so), can drop a connection
/// after a number of bytes, and can answer 403 on a link that was valid (an expiry). Every request is recorded.
/// </summary>
internal sealed class RangeHttpHandler : HttpMessageHandler
{
    private byte[] _content = [];

    /// <summary>The bytes the host holds.</summary>
    public byte[] Content
    {
        get => _content;
        set => _content = value;
    }

    public List<HttpRequestMessage> Requests { get; } = [];

    /// <summary>When set, the host answers 403 to every link that does not carry this query value (an expired link).</summary>
    public string? RequiredQuery { get; set; }

    /// <summary>When set, the host drops the connection after this many bytes of body.</summary>
    public int? DropAfterBytes { get; set; }

    /// <summary>The host drops this many requests, like a connection that goes down and comes back.</summary>
    public int DropFirstRequests { get; set; }

    /// <summary>The host answers with this status to the first N requests, then serves normally.</summary>
    public (HttpStatusCode Status, int Count) ForcedStatusForFirst { get; set; }

    /// <summary>When set, the host ignores Range headers and always serves the whole file from byte 0.</summary>
    public bool IgnoreRange { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (ForcedStatusForFirst.Count > 0)
        {
            var (status, count) = ForcedStatusForFirst;
            ForcedStatusForFirst = (status, count - 1);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent([]) });
        }

        if (DropFirstRequests > 0)
        {
            DropFirstRequests--;
            throw new HttpRequestException("the connection dropped");
        }

        if (RequiredQuery is not null && !request.RequestUri!.Query.Contains(RequiredQuery, StringComparison.Ordinal))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }

        var start = 0L;
        var end = Content.Length - 1L;
        if (!IgnoreRange && request.Headers.Range is { } range && range.Ranges.Count == 1)
        {
            start = range.Ranges.First().From ?? 0;
            end = Math.Min(range.Ranges.First().To ?? end, end);
            if (start > end)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            }
        }

        var body = Content.AsSpan((int)start, (int)(end + 1 - start)).ToArray();
        if (DropAfterBytes is { } drop && drop < body.Length)
        {
            body = body.AsSpan(0, drop).ToArray();
        }

        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(body),
        };
        response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, end - 1, Content.Length);
        return Task.FromResult(response);
    }
}

public sealed class LayerDownloaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-downloader-" + Guid.NewGuid().ToString("N"));
    private readonly RangeHttpHandler _handler = new();
    private readonly FakeClock _clock = new() { AutoAdvance = true };
    private readonly LayerDownloader _downloader;

    public LayerDownloaderTests()
    {
        Directory.CreateDirectory(_folder);
        _downloader = new LayerDownloader(new HttpClient(_handler), _clock, maxParallel: 2);
    }

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static BundleLayer LayerOf(byte[] content) =>
        new("base", "base", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);

    private string PartPath(string name) => Path.Combine(_folder, name);

    [Fact]
    public async Task A_whole_layer_is_downloaded_in_ranges_and_verified()
    {
        var content = RandomNumberGenerator.GetBytes(70_000);
        _handler.Content = content;
        var part = PartPath("whole.part");
        var progress = new List<long>();

        await _downloader.DownloadAsync(part, LayerOf(content),
            () => Task.FromResult("https://blob.example.com/layer?sig=one"),
            new ListProgress(progress), CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        // 70,000 bytes in 32 MiB ranges is one range; the request asked for the whole file.
        Assert.Single(_handler.Requests);
        Assert.Equal(new System.Net.Http.Headers.RangeHeaderValue(0, content.Length - 1), _handler.Requests.Single().Headers.Range);
        Assert.NotEmpty(progress);
        Assert.Equal(content.Length, progress[^1]);
    }

    [Fact]
    public async Task A_download_resumes_from_the_bytes_already_on_disk()
    {
        var content = RandomNumberGenerator.GetBytes(100_000);
        _handler.Content = content;
        var part = PartPath("resume.part");
        // A previous download put the first 40,000 bytes on disk.
        File.WriteAllBytes(part, content.AsSpan(0, 40_000).ToArray());

        await _downloader.DownloadAsync(part, LayerOf(content),
            () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        var ranges = _handler.Requests.Select(r => r.Headers.Range!.Ranges.First()).ToArray();
        Assert.All(ranges, range => Assert.Equal(40_000, range.From));
    }

    [Fact]
    public async Task A_dropped_connection_is_retried_from_the_same_range()
    {
        var content = RandomNumberGenerator.GetBytes(100_000);
        _handler.Content = content;
        _handler.DropFirstRequests = 1; // the first request goes down, the next goes through
        var part = PartPath("drop.part");

        await _downloader.DownloadAsync(part, LayerOf(content),
            () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.Equal(2, _handler.Requests.Count);
        // Both requests asked for the same range: the retry did not skip the bytes it had not written.
        Assert.Equal(_handler.Requests[0].Headers.Range, _handler.Requests[1].Headers.Range);
        Assert.Equal([TimeSpan.FromSeconds(1)], _clock.Delays);
    }

    [Fact]
    public async Task A_link_that_expires_mid_download_is_renewed_once_and_the_download_carries_on()
    {
        var content = RandomNumberGenerator.GetBytes(100_000);
        _handler.Content = content;
        _handler.RequiredQuery = "sig=second"; // the first link is already expired
        var part = PartPath("expire.part");
        var renewals = 0;

        await _downloader.DownloadAsync(part, LayerOf(content), async () =>
        {
            renewals++;
            await Task.Yield();
            // The first call hands out the link the route gave; the renewal hands out a fresh one.
            return renewals == 1 ? "https://blob.example.com/layer?sig=first" : "https://blob.example.com/layer?sig=second";
        }, null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.Equal(2, renewals);
        Assert.Equal("https://blob.example.com/layer?sig=first", _handler.Requests[0].RequestUri!.ToString());
        Assert.All(_handler.Requests.Skip(1), r => Assert.Contains("sig=second", r.RequestUri!.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_corrupted_layer_is_refused_and_deleted()
    {
        var content = RandomNumberGenerator.GetBytes(50_000);
        var layer = LayerOf(content);
        _handler.Content = content;
        var part = PartPath("corrupt.part");

        // The host serves different bytes than the digest the manifest says: the layer is not what it claims to be.
        _handler.Content = RandomNumberGenerator.GetBytes(50_000);
        var error = await Assert.ThrowsAsync<BundleInvalidException>(
            () => _downloader.DownloadAsync(part, layer,
                () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None));
        Assert.Contains("digest", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(part), "a layer that fails its digest is deleted");
    }

    [Fact]
    public async Task A_server_that_ignores_range_is_refused_and_the_file_is_not_kept()
    {
        var content = RandomNumberGenerator.GetBytes(100_000);
        _handler.Content = content;
        _handler.IgnoreRange = true;
        var part = PartPath("norange.part");
        // The file already holds 40,000 bytes: a server that ignores Range would serve bytes 0..99,999 over them.
        File.WriteAllBytes(part, content.AsSpan(0, 40_000).ToArray());

        var error = await Assert.ThrowsAsync<BundleInvalidException>(
            () => _downloader.DownloadAsync(part, LayerOf(content),
                () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None));
        Assert.Contains("range", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(part), "bytes that are not the layer are not kept");
    }

    [Fact]
    public async Task A_leftover_part_larger_than_the_layer_is_started_over()
    {
        var content = RandomNumberGenerator.GetBytes(50_000);
        _handler.Content = content;
        var part = PartPath("leftover.part");
        File.WriteAllBytes(part, new byte[90_000]);

        await _downloader.DownloadAsync(part, LayerOf(content),
            () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.All(_handler.Requests, r => Assert.Equal(0, r.Headers.Range!.Ranges.First().From));
    }

    [Fact]
    public async Task A_5xx_is_retried_with_backoff_and_then_succeeds()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        _handler.Content = content;
        var part = PartPath("retry.part");
        _handler.ForcedStatusForFirst = (HttpStatusCode.BadGateway, 1); // the first answer is a 502, the second goes through

        await _downloader.DownloadAsync(part, LayerOf(content),
            () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(1)], _clock.Delays);
    }

    /// <summary>Collects progress reports in order, on the caller's context.</summary>
    private sealed class ListProgress(List<long> reports) : IProgress<long>
    {
        public void Report(long value) => reports.Add(value);
    }
}
