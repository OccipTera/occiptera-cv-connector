using System.Diagnostics;
using System.Text;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Processes;

/// <summary>
/// Starts a worker the way 04 section 4 asks for: a clean environment built from scratch (nothing inherited from the service), the run token written
/// to the child's stdin and nowhere else, output captured, sanitized and bounded, a wall-clock limit, and the whole tree killed together.
/// On Windows the worker also lives in a Job Object (kill on close, no breakaway, a memory limit). On Linux the same contract holds through
/// the process tree kill; the stricter limits (rlimits, no-new-privs) are added to this class when the Linux build is made.
/// </summary>
public sealed class ProcessSandbox : IProcessSandbox
{
    // Headroom above the assignment's RAM limit before a process is held to it: Python and CUDA map more than they touch.
    private const double MemoryHeadroom = 1.5;

    private readonly TimeSpan _diskPollInterval;
    private readonly Func<string, long?> _freeSpaceProbe;

    public ProcessSandbox()
        : this(TimeSpan.FromMilliseconds(500))
    {
    }

    /// <param name="diskPollInterval">How often the run folder is measured against its disk limit.</param>
    public ProcessSandbox(TimeSpan diskPollInterval)
        : this(diskPollInterval, DiskUsage.FreeBytes)
    {
    }

    /// <param name="freeSpaceProbe">Test seam: reads the free space of a folder's volume.</param>
    internal ProcessSandbox(TimeSpan diskPollInterval, Func<string, long?> freeSpaceProbe)
    {
        _diskPollInterval = diskPollInterval > TimeSpan.Zero ? diskPollInterval : TimeSpan.FromMilliseconds(500);
        _freeSpaceProbe = freeSpaceProbe;
    }

    public IRunningProcess Start(ProcessSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var info = new ProcessStartInfo
        {
            FileName = spec.Executable,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in spec.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        // Nothing is inherited: start from an empty environment and add only what the connector decided.
        info.Environment.Clear();
        foreach (var (name, value) in spec.Environment)
        {
            info.Environment[name] = value;
        }

        WindowsJobObject? job = null;
        if (OperatingSystem.IsWindows())
        {
            job = new WindowsJobObject(spec.MemoryLimitMb > 0 ? (long)(spec.MemoryLimitMb * MemoryHeadroom * 1024 * 1024) : 0);
        }

        Process? process = null;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("The worker did not start.");
            if (OperatingSystem.IsWindows())
            {
                job!.Assign(process.Handle);
            }

            return new SandboxedProcess(process, job, spec, _diskPollInterval, _freeSpaceProbe);
        }
        catch
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }

            process?.Dispose();
            job?.Dispose();
            throw;
        }
    }

    private sealed class SandboxedProcess : IRunningProcess
    {
        private readonly Process _process;
        private readonly WindowsJobObject? _job;
        private readonly Queue<string> _tail = new();
        private readonly object _tailLock = new();
        private readonly Task _stdinWritten;
        private readonly Task _output;
        private readonly CancellationTokenSource _clock = new();
        private int _tailBytes;
        private readonly CancellationTokenSource _diskWatch = new();
        private volatile bool _timedOut;
        private volatile bool _diskLimitExceeded;

        public SandboxedProcess(Process process, WindowsJobObject? job, ProcessSpec spec, TimeSpan diskPollInterval, Func<string, long?> freeSpaceProbe)
        {
            _process = process;
            _job = job;
            _output = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
            // One JSON line with the token, then the pipe is closed: the worker reads it once and it is never anywhere else.
            _stdinWritten = WriteStdinAsync(process, spec.StdinLine);
            if (spec.WallClockLimit > TimeSpan.Zero)
            {
                _clock.CancelAfter(spec.WallClockLimit);
                _clock.Token.Register(() =>
                {
                    _timedOut = true;
                    KillTree();
                });
            }

            var watchScratch = !string.IsNullOrEmpty(spec.ScratchFolder) && spec.ScratchLimitBytes > 0;
            var watchFloor = !string.IsNullOrEmpty(spec.FreeSpaceFolder) && spec.MinFreeBytes > 0;
            if (watchScratch || watchFloor)
            {
                // The baseline is read here, before the worker has had a chance to write; a null reading is replaced by the first good one later.
                long? freeAtStart = watchFloor ? freeSpaceProbe(spec.FreeSpaceFolder!) : null;
                _ = Task.Run(() => WatchDiskAsync(spec, diskPollInterval, freeSpaceProbe, freeAtStart, _diskWatch.Token));
            }
        }

        // Measures the run folder while the worker runs and ends the worker (and what it started) when it holds more than its limit, and
        // ends it when the volume's free space falls below the floor and keeps falling. Never throws into the run: the folder is deleted
        // when the run ends, so any error just means "nothing to measure now".
        private async Task WatchDiskAsync(ProcessSpec spec, TimeSpan interval, Func<string, long?> freeSpaceProbe, long? freeAtStart, CancellationToken token)
        {
            var watchScratch = !string.IsNullOrEmpty(spec.ScratchFolder) && spec.ScratchLimitBytes > 0;
            var watchFloor = !string.IsNullOrEmpty(spec.FreeSpaceFolder) && spec.MinFreeBytes > 0;
            // freeAtStart is the free space at the start of the run: the floor only ends a run that is making the volume worse, not one on an
            // already-full machine. When the first reading failed, the first good reading on a later tick becomes the baseline.
            try
            {
                using var timer = new PeriodicTimer(interval);
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (HasEnded())
                    {
                        return;
                    }

                    var overScratch = watchScratch && DiskUsage.ExceedsLimit(spec.ScratchFolder!, spec.ScratchLimitBytes);
                    if (watchFloor && freeAtStart is null)
                    {
                        freeAtStart = freeSpaceProbe(spec.FreeSpaceFolder!);
                    }

                    var underFloor = watchFloor && freeAtStart is not null && DiskUsage.BelowFloor(spec.FreeSpaceFolder!, spec.MinFreeBytes, freeAtStart, freeSpaceProbe);
                    if ((overScratch || underFloor) && !token.IsCancellationRequested && !HasEnded())
                    {
                        _diskLimitExceeded = true;
                        KillTree();
                        return;
                    }
                }
            }
            catch (Exception)
            {
                // Cancelled at the end of the run, or the handle was disposed while measuring.
            }
        }

        private bool HasEnded()
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        public async Task<ProcessExit> WaitAsync(CancellationToken cancellationToken)
        {
            await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAny(_output, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken)).ConfigureAwait(false);
            await Task.WhenAny(_stdinWritten, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken)).ConfigureAwait(false);
            string tail;
            lock (_tailLock)
            {
                tail = LogSanitizer.Tail(string.Join('\n', _tail));
            }

            return new ProcessExit(_process.ExitCode, _timedOut, LooksLikeOutOfMemory(tail), tail, _diskLimitExceeded);
        }

        public void KillTree()
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    _job?.Terminate();
                }

                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _diskWatch.CancelAsync().ConfigureAwait(false);
            await _clock.CancelAsync().ConfigureAwait(false);
            KillTree(); // a worker never outlives its handle
            _process.Dispose();
            _job?.Dispose();
            _clock.Dispose();
            _diskWatch.Dispose();
        }

        private static async Task WriteStdinAsync(Process process, Secret line)
        {
            try
            {
                await process.StandardInput.WriteLineAsync(line.Reveal()).ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The worker exited before reading its token: its exit code tells the story.
            }
            finally
            {
                process.StandardInput.Close();
            }
        }

        private Task Pump(StreamReader reader) => Task.Run(async () =>
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                Remember(line);
            }
        });

        private void Remember(string line)
        {
            // Keep about the last 8 KB of output; the tail sent to the API is at most 4 KB after redaction.
            lock (_tailLock)
            {
                _tail.Enqueue(line);
                _tailBytes += line.Length + 1;
                while (_tailBytes > 8192 && _tail.Count > 1)
                {
                    _tailBytes -= _tail.Dequeue().Length + 1;
                }
            }
        }

        private static bool LooksLikeOutOfMemory(string tail) =>
            tail.Contains("MemoryError", StringComparison.Ordinal)
            || tail.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || tail.Contains("std::bad_alloc", StringComparison.Ordinal);
    }
}
