using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// A blob host that serves one byte array in ranges and lets a test hold one range back until the download is cancelled, so a range
/// that finishes after one that has not can be made to happen. Every range asked for is recorded.
/// </summary>
internal sealed class HoldingRangeHandler : HttpMessageHandler
{
    private readonly object _gate = new();

    public byte[] Content { get; set; } = [];

    /// <summary>Ranges whose answer waits until the request is cancelled (a range that never finishes).</summary>
    public HashSet<long> HoldStarts { get; } = [];

    /// <summary>The (start, finish) of every range asked for, in order.</summary>
    public List<(long Start, long Finish)> Ranges { get; } = [];

    public long BytesAskedFor
    {
        get
        {
            lock (_gate)
            {
                return Ranges.Sum(r => r.Finish - r.Start + 1);
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var range = request.Headers.Range!.Ranges.First();
        var start = range.From!.Value;
        var end = Math.Min(range.To ?? Content.Length - 1L, Content.Length - 1L);
        lock (_gate)
        {
            Ranges.Add((start, end));
        }

        if (HoldStarts.Contains(start))
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }

        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(Content.AsSpan((int)start, (int)(end + 1 - start)).ToArray()),
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, Content.Length);
        return response;
    }
}

/// <summary>The checkpoint beside a part (design 25 section 4.6): what a cancel leaves, what a resume trusts, what a restart keeps.</summary>
public sealed class LayerCheckpointTests : IDisposable
{
    private const string Url = "https://blob.example.com/layer?sig=one";
    private const int Range = 1000;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-checkpoint-" + Guid.NewGuid().ToString("N"));
    private readonly HoldingRangeHandler _handler = new();
    private readonly FakeClock _clock = new() { AutoAdvance = true };

    public LayerCheckpointTests()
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

    private LayerDownloader Downloader(int parallel = 4) => new(new HttpClient(_handler), _clock, parallel, Range);

    private static BundleLayer LayerOf(byte[] content) =>
        new("base", "base", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);

    // Ranges 4 and on are held too, so only ranges 0, 1 and 3 can ever write and "3,000 bytes received" can only mean those three are done.
    // Without this, a faster scheduler (Linux) lets range 4 start and finish before range 1, and the cancel lands with a gap after range 0.
    private void HoldAllAfterRangeThree(int contentLength)
    {
        for (var i = 4; i * Range < contentLength; i++)
        {
            _handler.HoldStarts.Add(i * Range);
        }
    }

    private string Part(string name) => Path.Combine(_folder, name);

    [Fact]
    public async Task A_finished_slice_is_recorded_and_a_verified_layer_leaves_no_checkpoint()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        _handler.Content = content;
        var part = Part("whole.part");
        var seen = new List<long?>();

        await Downloader(parallel: 2).DownloadAsync(part, LayerOf(content), () => Task.FromResult(Url),
            new CallbackProgress(_ => seen.Add(LayerDownloader.ReadCheckpoint(part))), CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.False(File.Exists(LayerDownloader.CheckpointPath(part)), "a verified part has no checkpoint");
        Assert.Contains(seen, value => value is > 0);
    }

    [Fact]
    public async Task A_cancel_with_four_ranges_in_flight_and_range_three_finished_before_range_two_cuts_the_part_to_the_contiguous_bytes()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        _handler.Content = content;
        _handler.HoldStarts.Add(2 * Range); // the third range (index 2) never finishes; ranges 0, 1 and 3 do
        HoldAllAfterRangeThree(content.Length);
        var part = Part("cancel.part");
        using var cancel = new CancellationTokenSource();

        var error = await Record.ExceptionAsync(() => Downloader().DownloadAsync(part, LayerOf(content), () => Task.FromResult(Url),
            new CallbackProgress(received =>
            {
                if (received >= 3 * Range)
                {
                    cancel.Cancel(); // ranges 0, 1 and 3 are done (3,000 bytes received), and range 2 is still waiting
                }
            }), cancel.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        // Range 3 sits past a gap: it is cut away, and what is kept is exactly ranges 0 and 1.
        Assert.Equal(2 * Range, new FileInfo(part).Length);
        Assert.Equal(content.AsSpan(0, 2 * Range).ToArray(), File.ReadAllBytes(part));
        Assert.Equal(2L * Range, LayerDownloader.ReadCheckpoint(part));
    }

    [Fact]
    public async Task A_resume_after_that_cancel_fetches_only_the_remaining_bytes_and_the_layer_verifies()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        _handler.Content = content;
        _handler.HoldStarts.Add(2 * Range); // the third range (index 2) never finishes; ranges 0, 1 and 3 do
        HoldAllAfterRangeThree(content.Length);
        var part = Part("resume.part");
        using var cancel = new CancellationTokenSource();
        await Record.ExceptionAsync(() => Downloader().DownloadAsync(part, LayerOf(content), () => Task.FromResult(Url),
            new CallbackProgress(received =>
            {
                if (received >= 3 * Range)
                {
                    cancel.Cancel();
                }
            }), cancel.Token));

        _handler.HoldStarts.Clear();
        _handler.Ranges.Clear();
        await Downloader().DownloadAsync(part, LayerOf(content), () => Task.FromResult(Url), null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.Equal(2 * Range, _handler.Ranges.Min(r => r.Start)); // nothing before the checkpoint is fetched again
        Assert.Equal(content.Length - 2L * Range, _handler.BytesAskedFor);
        Assert.False(File.Exists(LayerDownloader.CheckpointPath(part)));
    }

    [Fact]
    public async Task A_resume_trusts_the_checkpoint_and_not_the_length_of_a_file_that_may_hold_a_hole()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        _handler.Content = content;
        var part = Part("hole.part");
        // The checkpoint vouches for 2,000 bytes; the file is longer because a later range landed past a gap, and its bytes are garbage here.
        var onDisk = new byte[5_000];
        Array.Copy(content, onDisk, 2_000);
        RandomNumberGenerator.Fill(onDisk.AsSpan(2_000));
        await File.WriteAllBytesAsync(part, onDisk);
        LayerDownloader.WriteCheckpoint(part, 2_000);

        await Downloader().DownloadAsync(part, LayerOf(content), () => Task.FromResult(Url), null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.Equal(2_000, _handler.Ranges.Min(r => r.Start));
    }

    [Fact]
    public async Task A_tampered_part_that_claims_to_be_complete_still_fails_its_digest_and_is_deleted_with_its_checkpoint()
    {
        var content = RandomNumberGenerator.GetBytes(5_000);
        _handler.Content = content;
        var part = Part("tampered.part");
        await File.WriteAllBytesAsync(part, RandomNumberGenerator.GetBytes(5_000));
        LayerDownloader.WriteCheckpoint(part, 5_000);

        var error = await Assert.ThrowsAsync<BundleInvalidException>(
            () => Downloader().DownloadAsync(part, LayerOf(content), () => Task.FromResult(Url), null, CancellationToken.None));

        Assert.Contains("digest", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(LayerDownloader.CheckpointPath(part)));
        Assert.Empty(_handler.Ranges); // nothing was fetched: the bytes the checkpoint vouched for were all it needed
    }

    [Fact]
    public async Task A_part_with_no_checkpoint_resumes_from_its_length_as_before()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        _handler.Content = content;
        var part = Part("legacy.part");
        await File.WriteAllBytesAsync(part, content.AsSpan(0, 3_000).ToArray());

        await Downloader().DownloadAsync(part, LayerOf(content), () => Task.FromResult(Url), null, CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(part));
        Assert.Equal(3_000, _handler.Ranges.Min(r => r.Start));
    }

    [Fact]
    public void A_restart_keeps_a_checkpointed_part_cut_to_its_checkpoint_and_deletes_one_without()
    {
        File.WriteAllBytes(Part("kept.part"), new byte[5_000]);
        LayerDownloader.WriteCheckpoint(Part("kept.part"), 3_000);
        File.WriteAllBytes(Part("dropped.part"), new byte[4_000]);
        LayerDownloader.WriteCheckpoint(Part("orphan.part"), 1_000); // a checkpoint whose part is gone
        Directory.CreateDirectory(Part("half.tmp"));

        LayerStore.RemoveLeftovers(_folder);

        Assert.Equal(3_000, new FileInfo(Part("kept.part")).Length);
        Assert.Equal(3_000L, LayerDownloader.ReadCheckpoint(Part("kept.part")));
        Assert.False(File.Exists(Part("dropped.part")));
        Assert.False(File.Exists(Part("dropped.part.ok")));
        Assert.False(File.Exists(Part("orphan.part.ok")));
        Assert.False(Directory.Exists(Part("half.tmp")));
    }

    [Fact]
    public void A_restart_keeps_what_a_checkpoint_that_claims_more_than_the_file_holds_can_vouch_for()
    {
        File.WriteAllBytes(Part("short.part"), new byte[1_500]);
        LayerDownloader.WriteCheckpoint(Part("short.part"), 4_000);
        File.WriteAllText(Part("garbled.part"), "bytes");
        File.WriteAllText(Part("garbled.part.ok"), "not a number");

        LayerStore.RemoveLeftovers(_folder);

        Assert.Equal(1_500, new FileInfo(Part("short.part")).Length);
        Assert.Equal(1_500L, LayerDownloader.ReadCheckpoint(Part("short.part")));
        Assert.False(File.Exists(Part("garbled.part")), "an unreadable checkpoint vouches for nothing");
    }

    [Fact]
    public void A_layer_is_present_when_its_folder_marker_names_it_or_its_code_file_is_there_and_not_otherwise()
    {
        var baseLayer = new BundleLayer("base", "base", new string('a', 64), 10);
        var code = new BundleLayer("code", "code", new string('b', 64), 10);
        Assert.False(LayerStore.IsPresent(_folder, baseLayer));
        Assert.False(LayerStore.IsPresent(_folder, code));

        var folder = LayerStore.FolderFor(_folder, baseLayer.Sha256);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".layer-sha256"), new string('c', 64)); // another layer's marker
        Assert.False(LayerStore.IsPresent(_folder, baseLayer));
        File.WriteAllText(Path.Combine(folder, ".layer-sha256"), baseLayer.Sha256);
        File.WriteAllText(Path.Combine(_folder, code.Sha256 + ".fcl"), "x");

        Assert.True(LayerStore.IsPresent(_folder, baseLayer));
        Assert.True(LayerStore.IsPresent(_folder, code));
    }

    private sealed class CallbackProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
