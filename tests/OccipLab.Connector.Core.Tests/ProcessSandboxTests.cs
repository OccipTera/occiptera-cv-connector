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
}
