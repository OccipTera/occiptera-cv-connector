using System.Net;
using System.Net.Http.Headers;
using FoundryConnector.Bundles;
using FoundryConnector.Platform;

namespace FoundryConnector.Runtime.Native;

/// <summary>
/// Downloads one layer into <c>{sha256}.part</c> and verifies it (02 section 4, 04 section 6). The file is fetched in 32 MiB ranges,
/// a few at a time, and the ranges are appended in order: a dropped connection resumes from the bytes already on disk, and a link that
/// expires mid-download (a 403 or 401 from the blob host on a link that was valid) is replaced once per expiry by asking for a fresh
/// one. Transient answers (5xx, timeouts, dropped connections) are retried with backoff through the clock. Nothing that names a link
/// or its query string is ever put in an exception message.
/// </summary>
public sealed class LayerDownloader
{
    /// <summary>The size of one ranged GET.</summary>
    public const int RangeBytes = 32 * 1024 * 1024;

    /// <summary>The most ranges in flight at once.</summary>
    public const int DefaultMaxParallel = 4;

    private const int MaxRetries = 3;

    private readonly HttpClient _http;
    private readonly IClock _clock;
    private readonly int _maxParallel;

    public LayerDownloader(HttpClient http, IClock clock, int maxParallel = DefaultMaxParallel)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(clock);
        _http = http;
        _clock = clock;
        _maxParallel = maxParallel;
    }

    /// <summary>
    /// The layer's bytes at <paramref name="partPath"/>, checked against the manifest's digest and size.
    /// <paramref name="freshUrl"/> is called for the first link and again once per expiry; <paramref name="progress"/> reports the
    /// bytes on disk.
    /// </summary>
    public async Task DownloadAsync(
        string partPath, BundleLayer layer, Func<Task<string>> freshUrl, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(partPath);
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(freshUrl);

        var url = await freshUrl().ConfigureAwait(false);
        var part = new FileInfo(partPath);
        if (part.Exists && part.Length > layer.SizeBytes)
        {
            // More than the layer can hold: a leftover of something else. Start over.
            part.Delete();
        }

        var done = part.Exists ? part.Length : 0L;
        while (done < layer.SizeBytes)
        {
            try
            {
                done += await DownloadChunkAsync(url, done, layer.SizeBytes, partPath, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (ExpiredLinkException)
            {
                // The link that was valid has expired: ask for a fresh one and carry on from the bytes on disk.
                url = await freshUrl().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            await LayerVerifier.VerifyFileAsync(partPath, layer, cancellationToken).ConfigureAwait(false);
        }
        catch (BundleInvalidException)
        {
            // Bytes that are not the layer must not be resumed from: the next attempt starts again from nothing.
            part.Refresh();
            if (part.Exists)
            {
                part.Delete();
            }

            throw;
        }
    }

    /// <summary>Fetches the next slice of the layer, in parallel ranges, and returns the bytes it appended to the file.</summary>
    private async Task<long> DownloadChunkAsync(
        string url, long done, long total, string partPath, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var end = Math.Min(done + (long)_maxParallel * RangeBytes, total);
        var ranges = new List<(long Start, long Finish)>();
        for (var start = done; start < end; start += RangeBytes)
        {
            ranges.Add((start, Math.Min(start + RangeBytes, total)));
        }

        var results = new (long Bytes, bool Complete) [ranges.Count];
        var pending = new Queue<(int Index, Task<(long Bytes, bool Complete)> Task)>();
        try
        {
            for (var i = 0; i < ranges.Count; i++)
            {
                var (start, finish) = ranges[i];
                pending.Enqueue((i, FetchRangeAsync(url, start, finish, partPath, progress, cancellationToken)));
                if (pending.Count == _maxParallel)
                {
                    await AwaitNextAsync(pending, results).ConfigureAwait(false);
                }
            }

            while (pending.Count > 0)
            {
                await AwaitNextAsync(pending, results).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ranges still in flight must have stopped writing before the caller touches the file again.
            await Task.WhenAll(pending.Select(p => p.Task)).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
            throw;
        }

        for (var i = 0; i < ranges.Count; i++)
        {
            if (!results[i].Complete)
            {
                // The server answered a range it should not have: the bytes on disk are not the layer. Start over.
                new FileInfo(partPath).Delete();
                throw new BundleInvalidException("the blob store answered a range it should not have");
            }
        }

        return end - done;
    }

    private static async Task AwaitNextAsync(
        Queue<(int Index, Task<(long Bytes, bool Complete)> Task)> pending, (long Bytes, bool Complete)[] results)
    {
        var first = await Task.WhenAny(pending.Select(p => p.Task).ToArray()).ConfigureAwait(false);
        var kept = new Queue<(int Index, Task<(long Bytes, bool Complete)> Task)>();
        var index = -1;
        foreach (var p in pending)
        {
            if (ReferenceEquals(p.Task, first))
            {
                index = p.Index;
            }
            else
            {
                kept.Enqueue(p);
            }
        }

        pending.Clear();
        foreach (var p in kept)
        {
            pending.Enqueue(p);
        }

        results[index] = await first.ConfigureAwait(false);
    }

    private async Task<(long Bytes, bool Complete)> FetchRangeAsync(
        string url, long start, long finish, string partPath, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                var (bytes, complete) = await FetchRangeOnceAsync(url, start, finish, partPath, cancellationToken).ConfigureAwait(false);
                if (complete)
                {
                    progress?.Report(new FileInfo(partPath).Length);
                }

                return (bytes, complete);
            }
            catch (ExpiredLinkException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                if (attempt >= MaxRetries)
                {
                    throw new BundleInvalidException("the layer could not be downloaded");
                }

                attempt++;
                await _clock.DelayAsync(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<(long Bytes, bool Complete)> FetchRangeOnceAsync(
        string url, long start, long finish, string partPath, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        request.Headers.Range = new RangeHeaderValue(start, finish - 1);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            throw new ExpiredLinkException();
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The server says it holds nothing past this start: the bytes on disk are not the layer.
            return (0, false);
        }

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is >= (HttpStatusCode)500 and <= (HttpStatusCode)599)
            {
                throw new HttpRequestException("the blob store answered with an error");
            }

            // A 4xx that is not an expired link: the link is not right and a fresh one will not help.
            throw new BundleInvalidException("the blob store refused the layer link");
        }

        var actualStart = start;
        if (response.Content.Headers.ContentRange is { } contentRange)
        {
            // The server says which bytes it is sending: they must be the ones asked for.
            actualStart = contentRange.From ?? start;
        }

        if (actualStart != start)
        {
            // The bytes would land in the wrong place: the file on disk is not the layer.
            return (0, false);
        }

        var expected = finish - start;
        var received = 0L;
        // Several ranges write to the same file at once: they may share it, and each writes only its own slice.
        await using var stream = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, 1 << 20, useAsync: true);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[256 * 1024];
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            received += read;
            if (received > expected)
            {
                // More bytes than the range asked for: the file on disk is not the layer.
                return (0, false);
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        if (received != expected)
        {
            // The connection dropped mid-range: the retry resumes this same range.
            throw new HttpRequestException("the connection dropped");
        }

        return (received, true);
    }

    private sealed class ExpiredLinkException : Exception;
}
