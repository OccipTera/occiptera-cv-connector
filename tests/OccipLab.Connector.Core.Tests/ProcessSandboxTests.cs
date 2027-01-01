using System.Diagnostics;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Processes;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests;

public class ProcessSandboxTests
{
    private static readonly string Work = Path.GetTempPath();

    // A command that prints its standard input and then every variable in its environment, on the current operating system.
    private static (string Exe, string[] Args) EchoStdinAndEnvironment() => OperatingSystem.IsWindows()
        ? ("cmd.exe", ["/c", "more & set"])
        : ("/bin/sh", ["-c", "cat; env"]);

    private static (string Exe, string[] Args) SleepForAWhile() => OperatingSystem.IsWindows()
        ? ("cmd.exe", ["/c", "ping -n 40 127.0.0.1 > nul"])
        : ("/bin/sh", ["-c", "sleep 40"]);

    // The little a test command needs to find its own tools. (The real runtime decides what its worker needs; the sandbox adds nothing.)
    private static Dictionary<string, string> Base()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" };
        }

        var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        return new Dictionary<string, string> { ["SystemRoot"] = root, ["Path"] = Path.Combine(root, "System32") };
    }

    private static ProcessSpec Spec((string Exe, string[] Args) command, IReadOnlyDictionary<string, string>? extra = null,
        string stdin = "", TimeSpan? limit = null)
    {
        var env = Base();
        foreach (var (name, value) in extra ?? new Dictionary<string, string>())
        {
            env[name] = value;
        }

        return new ProcessSpec(command.Exe, command.Args, Work, env, new Secret(stdin), 0, limit ?? TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task The_worker_gets_the_token_on_stdin_and_only_the_environment_it_was_given()
    {
        var spec = Spec(EchoStdinAndEnvironment(), new Dictionary<string, string> { ["OCCIPLAB_KIND"] = "tracking.run" }, stdin: "plain-token-line");
        // Something that would normally be inherited from this process:
        Environment.SetEnvironmentVariable("FC_TEST_INHERITED", "should-not-reach-the-child");
        await using var process = new ProcessSandbox().Start(spec);
        var exit = await process.WaitAsync(CancellationToken.None);
        // The tail is redacted, but a plain test string is not a token shape, so it shows what the child saw.
        Assert.Contains("OCCIPLAB_KIND=tracking.run", exit.OutputTail, StringComparison.Ordinal);
        Assert.Contains("plain-token-line", exit.OutputTail, StringComparison.Ordinal); // it arrived on stdin ...
        Assert.DoesNotContain("FC_TEST_INHERITED", exit.OutputTail, StringComparison.Ordinal); // ... and nothing was inherited
        Assert.DoesNotContain(OperatingSystem.IsWindows() ? "USERPROFILE=" : "HOME=", exit.OutputTail, StringComparison.Ordinal);
        // The token is never in the environment block or the command line.
        Assert.DoesNotContain("plain-token-line=", exit.OutputTail, StringComparison.Ordinal);
        Assert.Equal(0, exit.ExitCode);
        Assert.False(exit.KilledByTimeout);
    }

    [Fact]
    public async Task A_token_the_worker_prints_is_hidden_in_the_tail_that_is_kept()
    {
        var jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJjb25uZWN0b3IifQ.c2lnbmF0dXJlLXZhbHVl";
        await using var process = new ProcessSandbox().Start(Spec(EchoStdinAndEnvironment(), stdin: jwt));
        var exit = await process.WaitAsync(CancellationToken.None);
        Assert.DoesNotContain("eyJhbGci", exit.OutputTail, StringComparison.Ordinal);
        Assert.Contains(LogSanitizer.Replacement, exit.OutputTail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_past_its_wall_clock_limit_is_killed_and_reported_as_a_timeout()
    {
        await using var process = new ProcessSandbox().Start(Spec(SleepForAWhile(), limit: TimeSpan.FromSeconds(1)));
        var started = Stopwatch.StartNew();
        var exit = await process.WaitAsync(CancellationToken.None);
        Assert.True(exit.KilledByTimeout);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), "the worker should have been killed after about a second");
    }

    [Fact]
    public async Task Killing_the_tree_ends_the_worker_and_what_it_started()
    {
        var before = Process.GetProcessesByName(OperatingSystem.IsWindows() ? "PING" : "sleep").Length;
        await using var process = new ProcessSandbox().Start(Spec(SleepForAWhile()));
        await Task.Delay(1500); // let the command start its own child
        process.KillTree();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await process.WaitAsync(cancel.Token);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        int after;
        do
        {
            after = Process.GetProcessesByName(OperatingSystem.IsWindows() ? "PING" : "sleep").Length;
            if (after <= before)
            {
                break;
            }

            await Task.Delay(200);
        }
        while (DateTime.UtcNow < deadline);

        Assert.True(after <= before, "the worker's own child process was left running");
    }

    [Fact]
    public async Task Disposing_the_handle_never_leaves_a_worker_running()
    {
        var before = Process.GetProcessesByName(OperatingSystem.IsWindows() ? "PING" : "sleep").Length;
        var process = new ProcessSandbox().Start(Spec(SleepForAWhile()));
        await Task.Delay(1500);
        await process.DisposeAsync();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        int after;
        do
        {
            after = Process.GetProcessesByName(OperatingSystem.IsWindows() ? "PING" : "sleep").Length;
            if (after <= before)
            {
                break;
            }

            await Task.Delay(200);
        }
        while (DateTime.UtcNow < deadline);

        Assert.True(after <= before);
    }

    [Fact]
    public async Task Output_that_looks_like_running_out_of_memory_is_reported_as_such()
    {
        var command = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "echo MemoryError: unable to allocate & exit /b 1" })
            : ("/bin/sh", new[] { "-c", "echo 'MemoryError: unable to allocate'; exit 1" });
        await using var process = new ProcessSandbox().Start(Spec(command));
        var exit = await process.WaitAsync(CancellationToken.None);
        Assert.True(exit.OutOfMemory);
        Assert.Equal(1, exit.ExitCode);
    }

    // ---- the run's disk limit (#521) ----

    private static string NewScratch()
    {
        var folder = Path.Combine(Path.GetTempPath(), "occiplab-scratch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static (string Exe, string[] Args) WriteThenSleep(int bytes) => OperatingSystem.IsWindows()
        ? ("cmd.exe", ["/c", $"fsutil file createnew big.bin {bytes} > nul & ping -n 40 127.0.0.1 > nul"])
        : ("/bin/sh", ["-c", $"head -c {bytes} /dev/zero > big.bin; sleep 40"]);

    private static ProcessSpec ScratchSpec((string Exe, string[] Args) command, string scratch, long limitBytes, TimeSpan? clock = null) =>
        Spec(command) with { WorkingDirectory = scratch, WallClockLimit = clock ?? TimeSpan.FromSeconds(60), ScratchFolder = scratch, ScratchLimitBytes = limitBytes };

    [Fact]
    public async Task A_worker_that_writes_past_its_disk_limit_is_killed_and_reported_with_the_flag()
    {
        var scratch = NewScratch();
        try
        {
            await using var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100)).Start(ScratchSpec(WriteThenSleep(3_000_000), scratch, 1_000_000));
            var started = Stopwatch.StartNew();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var exit = await process.WaitAsync(cancel.Token);
            Assert.True(exit.DiskLimitExceeded);
            Assert.False(exit.KilledByTimeout);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(25), "the worker should have been killed within a few polls");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task A_worker_under_its_disk_limit_is_left_alone()
    {
        var scratch = NewScratch();
        try
        {
            var command = OperatingSystem.IsWindows()
                ? ("cmd.exe", new[] { "/c", "echo small > small.txt & ping -n 3 127.0.0.1 > nul" })
                : ("/bin/sh", new[] { "-c", "echo small > small.txt; sleep 1" });
            await using var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100)).Start(ScratchSpec(command, scratch, 1_000_000));
            var exit = await process.WaitAsync(CancellationToken.None);
            Assert.False(exit.DiskLimitExceeded);
            Assert.Equal(0, exit.ExitCode);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task A_run_that_was_stopped_is_not_flagged_when_the_folder_grows_afterwards()
    {
        var scratch = NewScratch();
        try
        {
            await using var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100)).Start(ScratchSpec(SleepForAWhile(), scratch, 1_000_000));
            await Task.Delay(300);
            process.KillTree(); // the run was cancelled
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var exit = await process.WaitAsync(cancel.Token);
            await File.WriteAllBytesAsync(Path.Combine(scratch, "late.bin"), new byte[3_000_000]);
            await Task.Delay(500); // several polls with the folder over the limit
            Assert.False(exit.DiskLimitExceeded);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task A_run_that_finished_is_not_flagged_when_the_folder_is_over_the_limit_at_the_end()
    {
        var scratch = NewScratch();
        try
        {
            var command = OperatingSystem.IsWindows()
                ? ("cmd.exe", new[] { "/c", "exit /b 0" })
                : ("/bin/sh", new[] { "-c", "exit 0" });
            await File.WriteAllBytesAsync(Path.Combine(scratch, "big.bin"), new byte[3_000_000]);
            // A long poll: the worker is gone before the first measurement, so nothing is killed or flagged.
            await using var process = new ProcessSandbox(TimeSpan.FromSeconds(2)).Start(ScratchSpec(command, scratch, 1_000_000));
            var exit = await process.WaitAsync(CancellationToken.None);
            Assert.False(exit.DiskLimitExceeded);
            Assert.Equal(0, exit.ExitCode);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void A_link_to_a_large_folder_is_not_counted_and_a_large_file_is()
    {
        var outside = NewScratch();
        var scratch = NewScratch();
        try
        {
            File.WriteAllBytes(Path.Combine(outside, "huge.bin"), new byte[3_000_000]);
            var link = Path.Combine(scratch, "link");
            if (OperatingSystem.IsWindows())
            {
                using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
                mklink.WaitForExit();
                Assert.Equal(0, mklink.ExitCode);
            }
            else
            {
                Directory.CreateSymbolicLink(link, outside);
            }

            File.WriteAllBytes(Path.Combine(scratch, "small.bin"), new byte[1000]);
            Assert.False(DiskUsage.ExceedsLimit(scratch, 1_000_000));
            Directory.CreateDirectory(Path.Combine(scratch, "tmp", "deep"));
            File.WriteAllBytes(Path.Combine(scratch, "tmp", "deep", "big.bin"), new byte[1_500_000]);
            Assert.True(DiskUsage.ExceedsLimit(scratch, 1_000_000));
        }
        finally
        {
            // Remove the link first so deleting the run folder never reaches the outside folder.
            var link = Path.Combine(scratch, "link");
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }

            Directory.Delete(scratch, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_folder_deleted_mid_walk_does_not_discard_the_bytes_already_counted()
    {
        var scratch = NewScratch();
        try
        {
            File.WriteAllBytes(Path.Combine(scratch, "root.bin"), new byte[600_000]);
            var gone = Directory.CreateDirectory(Path.Combine(scratch, "gone")).FullName;
            Directory.CreateDirectory(Path.Combine(scratch, "big"));
            File.WriteAllBytes(Path.Combine(scratch, "big", "big.bin"), new byte[600_000]);

            // The worker removes a folder while it is being walked: the walk goes on with the rest and keeps the sum.
            var over = DiskUsage.ExceedsLimit(scratch, 1_000_000, dir =>
            {
                if (!string.Equals(dir, scratch, StringComparison.Ordinal) && Directory.Exists(gone))
                {
                    Directory.Delete(gone, recursive: true);
                }
            });

            Assert.True(over);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void A_missing_folder_is_not_over_the_limit_and_does_not_throw()
    {
        Assert.False(DiskUsage.ExceedsLimit(Path.Combine(Path.GetTempPath(), "occiplab-gone-" + Guid.NewGuid().ToString("N")), 10));
    }

    [Fact]
    public async Task The_run_folder_can_still_be_removed_right_after_the_worker_was_killed_over_the_limit()
    {
        var scratch = NewScratch();
        await using (var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100)).Start(ScratchSpec(WriteThenSleep(3_000_000), scratch, 1_000_000)))
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var exit = await process.WaitAsync(cancel.Token);
            Assert.True(exit.DiskLimitExceeded);
        }

        Directory.Delete(scratch, recursive: true); // as the run cleanup does
        Assert.False(Directory.Exists(scratch));
    }

    [Fact]
    public async Task A_worker_is_killed_when_the_data_volume_free_space_falls_below_the_floor_and_keeps_falling()
    {
        var scratch = NewScratch();
        try
        {
            // The volume looked fine when the run started; the worker's writes push it under the floor and keep pushing.
            var calls = 0;
            long? Probe(string _) => Interlocked.Increment(ref calls) == 1 ? 10L * 1024 * 1024 * 1024 : 1L * 1024 * 1024 * 1024;
            var spec = Spec(SleepForAWhile()) with { FreeSpaceFolder = scratch, MinFreeBytes = 5L * 1024 * 1024 * 1024 };
            await using var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100), Probe).Start(spec);
            var started = Stopwatch.StartNew();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var exit = await process.WaitAsync(cancel.Token);
            Assert.True(exit.DiskLimitExceeded);
            Assert.False(exit.KilledByTimeout);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(25), "the worker should have been killed within a few polls");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task A_first_unreadable_volume_reading_is_replaced_by_the_first_good_one_and_the_floor_still_applies()
    {
        var scratch = NewScratch();
        try
        {
            // The baseline read at start fails (null); the next reading is good (10 GiB), and later ones fall below the floor.
            var calls = 0;
            long? Probe(string _) => Interlocked.Increment(ref calls) switch
            {
                1 => null,
                2 => 10L * 1024 * 1024 * 1024,
                _ => 1L * 1024 * 1024 * 1024,
            };
            var spec = Spec(SleepForAWhile()) with { FreeSpaceFolder = scratch, MinFreeBytes = 5L * 1024 * 1024 * 1024 };
            await using var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100), Probe).Start(spec);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var exit = await process.WaitAsync(cancel.Token);
            Assert.True(exit.DiskLimitExceeded);
            Assert.False(exit.KilledByTimeout);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task A_worker_is_left_alone_when_the_data_volume_was_already_under_the_floor()
    {
        var scratch = NewScratch();
        try
        {
            // The machine was already under the floor and the free space does not drop: the run is not the cause, so it is not ended.
            long? Probe(string _) => 1L * 1024 * 1024 * 1024;
            var command = OperatingSystem.IsWindows()
                ? ("cmd.exe", new[] { "/c", "echo small > small.txt & ping -n 3 127.0.0.1 > nul" })
                : ("/bin/sh", new[] { "-c", "echo small > small.txt; sleep 1" });
            var spec = Spec(command) with { FreeSpaceFolder = scratch, MinFreeBytes = 5L * 1024 * 1024 * 1024 };
            await using var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100), Probe).Start(spec);
            var exit = await process.WaitAsync(CancellationToken.None);
            Assert.False(exit.DiskLimitExceeded);
            Assert.Equal(0, exit.ExitCode);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task A_worker_is_left_alone_when_the_floor_is_off_and_free_space_falls()
    {
        var scratch = NewScratch();
        try
        {
            // The floor is off (MinFreeBytes 0): even a probe that reports free space falling below 5 GiB must not end the run.
            var calls = 0;
            long? Probe(string _) => Interlocked.Increment(ref calls) == 1 ? 10L * 1024 * 1024 * 1024 : 1L * 1024 * 1024 * 1024;
            var command = OperatingSystem.IsWindows()
                ? ("cmd.exe", new[] { "/c", "echo small > small.txt & ping -n 3 127.0.0.1 > nul" })
                : ("/bin/sh", new[] { "-c", "echo small > small.txt; sleep 1" });
            var spec = Spec(command) with { FreeSpaceFolder = scratch, MinFreeBytes = 0 };
            await using var process = new ProcessSandbox(TimeSpan.FromMilliseconds(100), Probe).Start(spec);
            var exit = await process.WaitAsync(CancellationToken.None);
            Assert.False(exit.DiskLimitExceeded);
            Assert.Equal(0, exit.ExitCode);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }
}
