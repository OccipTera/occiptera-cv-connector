using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FoundryConnector.Bundles;
using FoundryConnector.Platform;

namespace FoundryConnector.Runtime.Native;

/// <summary>
/// Downloads one layer into <c>{sha256}.part</c> and verifies it (02 section 4, 04 section 6). The file is fetched in 32 MiB ranges,
/// a few at a time, and the ranges are appended in order: a dropped connection resumes from the bytes already on disk, and a link that
/// expires mid-download (a 403 or 401 from the blob host on a link that was valid) is replaced once per expiry by asking for a fresh
/// one. Transient answers (5xx, timeouts, dropped connections) are retried with backoff through the clock. Nothing that names a link
/// or its query string is ever put in an exception message.
/// <para>
/// Beside the part, <c>{sha256}.part.ok</c> holds the count of contiguous bytes known to be written (design 25 section 4.6), flushed after each
/// slice. Ranges run in parallel, so a stop can leave a range finished past one that did not: on any failure or cancel the part is cut back to the
/// contiguous bytes, and a resume, in the same run or after a restart, starts from the checkpoint and never from a hole.
/// </para>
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
    private readonly int _rangeBytes;

    /// <param name="http">The client the ranges are fetched with.</param>
    /// <param name="clock">The clock the retries' backoff waits on.</param>
    /// <param name="maxParallel">The most ranges in flight at once.</param>
    /// <param name="rangeBytes">The size of one ranged GET; smaller than the default only in tests, so a layer of a few kilobytes spans several ranges.</param>
    public LayerDownloader(HttpClient http, IClock clock, int maxParallel = DefaultMaxParallel, int rangeBytes = RangeBytes)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThan(rangeBytes, 1);
        _http = http;
        _clock = clock;
        _maxParallel = maxParallel;
        _rangeBytes = rangeBytes;
    }

    /// <summary>The checkpoint beside a part file: one line, the count of contiguous bytes known to be written.</summary>
    public static string CheckpointPath(string partPath) => partPath + ".ok";

    /// <summary>The bytes the checkpoint vouches for, or null when there is no readable checkpoint.</summary>
    public static long? ReadCheckpoint(string partPath)
    {
        try
        {
            var text = File.ReadAllText(CheckpointPath(partPath)).Trim();
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Records the contiguous bytes written and flushes them to disk, so a restart can trust them.</summary>
    public static void WriteCheckpoint(string partPath, long bytes)
    {
        using var stream = new FileStream(CheckpointPath(partPath), FileMode.Create, FileAccess.Write, FileShare.Read);
        stream.Write(Encoding.ASCII.GetBytes(bytes.ToString(CultureInfo.InvariantCulture)));
        stream.Flush(flushToDisk: true);
    }

    /// <summary>Removes a part's checkpoint; a missing one is not an error.</summary>
    public static void DeleteCheckpoint(string partPath)
    {
        try
        {
            File.Delete(CheckpointPath(partPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind, it is deleted with the part at the next start.
        }
    }

    /// <summary>Cuts a part back to <paramref name="bytes"/>; a part that is shorter, gone or locked is left as it is.</summary>
    public static void TruncateTo(string partPath, long bytes)
    {
        try
        {
            using var stream = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            if (stream.Length > bytes)
            {
                stream.SetLength(bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing to cut; the whole-file digest still decides before anything is used.
        }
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
            DeleteCheckpoint(partPath);
            part.Refresh();
        }

        var done = 0L;
        if (part.Exists)
        {
            // With a checkpoint only the bytes it vouches for are trusted (parallel ranges can leave a hole past it); without one the file's length is.
            done = ReadCheckpoint(partPath) is { } vouched ? Math.Min(vouched, part.Length) : part.Length;
            TruncateTo(partPath, done);
            WriteCheckpoint(partPath, done);
        }
        else
        {
            DeleteCheckpoint(partPath);
        }

        var slice = new SliceState();
        try
        {
            while (done < layer.SizeBytes)
            {
                slice.ContiguousEnd = done;
                try
                {
                    done += await DownloadSliceAsync(url, done, layer.SizeBytes, partPath, progress, slice, cancellationToken).ConfigureAwait(false);
                    WriteCheckpoint(partPath, done);
                }
                catch (ExpiredLinkException)
                {
                    // The link that was valid has expired: ask for a fresh one and carry on from the contiguous bytes on disk.
                    done = Math.Max(done, slice.ContiguousEnd);
                    url = await freshUrl().ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch
        {
            // A cancel or a failure; every range in flight has stopped by now. Keep the bytes that are contiguous from the start, cut what follows,
            // and say so in the checkpoint: a range that finished after a gap is discarded, so a resume never trusts a hole. A part that was
            // deleted (the server's answer showed it was not the layer) leaves no checkpoint behind either.
            var keep = Math.Max(done, slice.ContiguousEnd);
            if (File.Exists(partPath))
            {
                TruncateTo(partPath, keep);
                try
                {
                    WriteCheckpoint(partPath, keep);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The original failure is what the caller must see; with no checkpoint the next start deletes the part and begins again.
                    DeleteCheckpoint(partPath);
                }
            }
            else
            {
                DeleteCheckpoint(partPath);
            }

            throw;
        }

        try
        {
            await LayerVerifier.VerifyFileAsync(partPath, layer, cancellationToken).ConfigureAwait(false);
            DeleteCheckpoint(partPath); // the whole file is verified: the checkpoint has done its job
        }
        catch (BundleInvalidException)
        {
            // Bytes that are not the layer must not be resumed from: the next attempt starts again from nothing.
            part.Refresh();
            if (part.Exists)
            {
                part.Delete();
            }

            DeleteCheckpoint(partPath);
            throw;
        }
    }

    /// <summary>Fetches the next slice of the layer, in parallel ranges, and returns the bytes it appended to the file.</summary>
    private async Task<long> DownloadSliceAsync(
        string url, long done, long total, string partPath, IProgress<long>? progress, SliceState state, CancellationToken cancellationToken)
    {
        var end = Math.Min(done + (long)_maxParallel * _rangeBytes, total);
        var ranges = new List<(long Start, long Finish)>();
        for (var start = done; start < end; start += _rangeBytes)
        {
            ranges.Add((start, Math.Min(start + _rangeBytes, total)));
        }

        var results = new (long Bytes, bool Complete) [ranges.Count];
        var all = new List<Task<(long Bytes, bool Complete)>>();
        var pending = new Queue<(int Index, Task<(long Bytes, bool Complete)> Task)>();
        try
        {
            for (var i = 0; i < ranges.Count; i++)
            {
                var (start, finish) = ranges[i];
                var fetch = FetchRangeAsync(url, start, finish, partPath, progress, cancellationToken);
                all.Add(fetch);
                pending.Enqueue((i, fetch));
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
            // The bytes that are certain: the ranges that finished, counted from the start of this slice up to the first one that did not.
            var contiguous = done;
            for (var i = 0; i < all.Count && all[i].IsCompletedSuccessfully && all[i].Result.Complete; i++)
            {
                contiguous = ranges[i].Finish;
            }

            state.ContiguousEnd = contiguous;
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

    /// <summary>Where the contiguous bytes of the slice in flight end; set when a slice fails, so the caller keeps exactly those.</summary>
    private sealed class SliceState
    {
        public long ContiguousEnd { get; set; }
    }

    private sealed class ExpiredLinkException : Exception;
}
