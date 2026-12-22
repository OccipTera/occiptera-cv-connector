using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Runtime.Native;

/// <summary>
/// Downloads one layer into <c>{sha256}.part</c> and verifies it (02 section 4, 04 section 6). The file is fetched in 8 MiB ranges,
/// eight in flight at a time (a sliding window, not slices), each written at its own place: a dropped connection resumes from the bytes already on disk, and a link that
/// expires mid-download (a 403 or 401 from the blob host on a link that was valid) is replaced once per expiry by asking for a fresh
/// one. Transient answers (5xx, timeouts, dropped connections) are retried with backoff through the clock. Nothing that names a link
/// or its query string is ever put in an exception message.
/// <para>
/// Beside the part, <c>{sha256}.part.ok</c> holds the count of contiguous bytes known to be written (design 25 section 4.6), flushed as the ranges finish in order
/// (at most once a second). Ranges run in parallel, so a stop can leave a range finished past one that did not: on any failure or cancel the part is cut back to the
/// contiguous bytes, and a resume, in the same run or after a restart, starts from the checkpoint and never from a hole.
/// </para>
/// </summary>
public sealed class LayerDownloader
{
    /// <summary>The size of one ranged GET. Small enough that a slow range is soon replaced by the next, large enough that a request is cheap beside its bytes.</summary>
    public const int RangeBytes = 8 * 1024 * 1024;

    /// <summary>The ranges kept in flight at once (a new one starts as soon as any finishes).</summary>
    public const int DefaultMaxParallel = 8;

    /// <summary>The progress callback is called at most this often while bytes arrive (and when a range ends).</summary>
    public static readonly TimeSpan ProgressEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>The checkpoint is flushed at most this often.</summary>
    public static readonly TimeSpan CheckpointEvery = TimeSpan.FromSeconds(1);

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
    /// bytes received so far (at most every <see cref="ProgressEvery"/>, and when a range ends), so a speed can be measured from it.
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

        Transfer? transfer = null;
        try
        {
            while (done < layer.SizeBytes)
            {
                transfer = new Transfer(done, layer.SizeBytes, _rangeBytes, progress);
                try
                {
                    await RunWindowAsync(url, transfer, partPath, cancellationToken).ConfigureAwait(false);
                    done = layer.SizeBytes;
                    WriteCheckpoint(partPath, done);
                }
                catch (ExpiredLinkException)
                {
                    // The link that was valid has expired: ask for a fresh one and carry on from the contiguous bytes on disk.
                    done = Math.Max(done, transfer.ContiguousEnd());
                    TruncateTo(partPath, done);
                    WriteCheckpoint(partPath, done);
                    url = await freshUrl().ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch
        {
            // A cancel or a failure; every range in flight has stopped by now. Keep the bytes that are contiguous from the start, including what
            // the range at the front had written when it stopped, cut what follows, and say so in the checkpoint: a range that finished after a gap
            // is discarded, so a resume never trusts a hole. A part that was deleted (the server's answer showed it was not the layer) leaves no
            // checkpoint behind either.
            var keep = Math.Max(done, transfer?.ContiguousEnd() ?? done);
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

        transfer?.ReportNow();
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

    /// <summary>
    /// Fetches the rest of the layer as a sliding window: <c>maxParallel</c> ranges are in flight at all times, and a new one starts the moment any
    /// finishes, so one slow range never idles the other connections. The checkpoint follows the contiguous end as ranges finish in order.
    /// </summary>
    private async Task RunWindowAsync(string url, Transfer transfer, string partPath, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new List<(int Index, Task<bool> Task)>();
        var next = 0;
        var wrongBytes = false;
        try
        {
            while (true)
            {
                while (inFlight.Count < _maxParallel && next < transfer.RangeCount)
                {
                    var index = next++;
                    inFlight.Add((index, FetchRangeAsync(url, transfer, index, partPath, stop.Token)));
                }

                if (inFlight.Count == 0)
                {
                    break;
                }

                var finished = await Task.WhenAny(inFlight.Select(f => f.Task)).ConfigureAwait(false);
                var entry = inFlight.First(f => ReferenceEquals(f.Task, finished));
                inFlight.Remove(entry);
                if (!await finished.ConfigureAwait(false))
                {
                    wrongBytes = true;
                    throw new BundleInvalidException("the blob store answered a range it should not have");
                }

                transfer.Complete(entry.Index);
                transfer.ReportNow();
                if (transfer.CheckpointDue())
                {
                    WriteCheckpoint(partPath, transfer.CompletedEnd());
                }
            }
        }
        catch
        {
            // Ranges still in flight must have stopped writing before the caller touches the file again.
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(inFlight.Select(f => f.Task)).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
            if (wrongBytes)
            {
                // The server answered a range it should not have: the bytes on disk are not the layer. Start over.
                new FileInfo(partPath).Delete();
            }

            throw;
        }
    }

    private async Task<bool> FetchRangeAsync(string url, Transfer transfer, int index, string partPath, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                return await FetchRangeOnceAsync(url, transfer, index, partPath, cancellationToken).ConfigureAwait(false);
            }
            catch (ExpiredLinkException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                // What this attempt received is not counted twice: the retry fetches the whole range again.
                transfer.Rewind(index);
                if (attempt >= MaxRetries)
                {
                    // The bytes already written are kept: this is a connection that kept failing, not a layer that is wrong.
                    throw new HttpRequestException("the layer could not be downloaded");
                }

                attempt++;
                await _clock.DelayAsync(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> FetchRangeOnceAsync(string url, Transfer transfer, int index, string partPath, CancellationToken cancellationToken)
    {
        var (start, finish) = transfer.RangeOf(index);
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
            return false;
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
            return false;
        }

        var expected = finish - start;
        var received = 0L;
        // Several ranges write to the same file at once: they may share it, and each writes only its own slice. The stream is not buffered, so
        // what the transfer counts as written has been handed to the file when it is counted.
        await using var stream = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, 1, useAsync: true);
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
                return false;
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            transfer.Wrote(index, read);
        }

        if (received != expected)
        {
            // The connection dropped mid-range: the retry resumes this same range.
            throw new HttpRequestException("the connection dropped");
        }

        return true;
    }

    /// <summary>
    /// One run of the window over the bytes from <c>start</c> to the end of the layer: which ranges have finished, how much the others have
    /// written, the bytes received (the progress), and when progress and the checkpoint were last written.
    /// </summary>
    private sealed class Transfer
    {
        private readonly object _gate = new();
        private readonly long _start;
        private readonly long _total;
        private readonly long _rangeBytes;
        private readonly IProgress<long>? _progress;
        private readonly bool[] _complete;
        private readonly long[] _written;
        private long _received;
        private long _lastReport = long.MinValue;
        private long _lastCheckpoint = Stopwatch.GetTimestamp();

        public Transfer(long start, long total, long rangeBytes, IProgress<long>? progress)
        {
            _start = start;
            _total = total;
            _rangeBytes = rangeBytes;
            _progress = progress;
            RangeCount = (int)((total - start + rangeBytes - 1) / rangeBytes);
            _complete = new bool[RangeCount];
            _written = new long[RangeCount];
            _received = start;
        }

        public int RangeCount { get; }

        public (long Start, long Finish) RangeOf(int index)
        {
            var from = _start + index * _rangeBytes;
            return (from, Math.Min(from + _rangeBytes, _total));
        }

        /// <summary>Counts bytes of a range that are written; reports them when the last report is old enough.</summary>
        public void Wrote(int index, int bytes)
        {
            lock (_gate)
            {
                _written[index] += bytes;
                _received += bytes;
                ReportLocked(force: false);
            }
        }

        /// <summary>Forgets what a failed attempt at a range wrote: the retry fetches it again.</summary>
        public void Rewind(int index)
        {
            lock (_gate)
            {
                _received -= _written[index];
                _written[index] = 0;
            }
        }

        public void Complete(int index)
        {
            lock (_gate)
            {
                _complete[index] = true;
            }
        }

        public void ReportNow()
        {
            lock (_gate)
            {
                ReportLocked(force: true);
            }
        }

        /// <summary>True at most once a second: a flush to disk for every finished range would cost more than it saves.</summary>
        public bool CheckpointDue()
        {
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(_lastCheckpoint, now) < CheckpointEvery)
                {
                    return false;
                }

                _lastCheckpoint = now;
                return true;
            }
        }

        /// <summary>The end of the ranges that finished one after the other from the start.</summary>
        public long CompletedEnd()
        {
            lock (_gate)
            {
                var i = 0;
                while (i < RangeCount && _complete[i])
                {
                    i++;
                }

                return i == RangeCount ? _total : _start + i * _rangeBytes;
            }
        }

        /// <summary>The end of the bytes that are on disk without a hole: the finished ranges from the start, and what the range after them has written.</summary>
        public long ContiguousEnd()
        {
            lock (_gate)
            {
                // A range that has written all its bytes counts as finished even if the loop has not marked it yet.
                var i = 0;
                while (i < RangeCount && (_complete[i] || _written[i] >= RangeOf(i).Finish - RangeOf(i).Start))
                {
                    i++;
                }

                return i == RangeCount ? _total : _start + i * _rangeBytes + _written[i];
            }
        }

        private void ReportLocked(bool force)
        {
            var now = Stopwatch.GetTimestamp();
            if (!force && _lastReport != long.MinValue && Stopwatch.GetElapsedTime(_lastReport, now) < ProgressEvery)
            {
                return;
            }

            _lastReport = now;
            _progress?.Report(_received);
        }
    }

    private sealed class ExpiredLinkException : Exception;
}
