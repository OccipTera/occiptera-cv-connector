using OccipLab.Connector.Api;
using OccipLab.Connector.Cli;
using OccipLab.Connector.Cli.Host;
using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Doctor;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Platform.Ipc;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The host with fakes (Q35): it starts the loop and stops cleanly when the token fires, a key file is refused without
/// --dev, and an http address is refused without --dev.
/// </summary>
public sealed class ConnectorHostTests : IDisposable
{
    private readonly string _folder;

    public ConnectorHostTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "occiplab-connector-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private sealed class FakeMetrics : IMachineMetrics
    {
        public int FreeRamMb => 16384;

        public int FreeDiskGb(string folder) => 500;
    }

    private (ConnectorHost Host, WorkLoop Loop, FakeClock Clock, FakeSecretStore Secrets, FakeLog Log) BuildHost(
        bool paired, bool withPipe)
    {
        var paths = new FakePaths(_folder);
        var clock = new FakeClock();
        var api = new FakeConnectorApi();
        var probe = new FakeGpuProbe();
        var runtime = new FakeRuntime();
        var power = new FakePower();
        var configStore = new FakeConfigStore
        {
            Config = ConnectorConfig.Default with { ApiBaseUrl = "https://api.example.com", MachineName = "Desk PC" },
        };
        var secrets = new FakeSecretStore { Credential = paired ? new Secret("cvfc_PL1.AG1.x") : null };
        var log = new FakeLog();
        var loop = new WorkLoop(api, probe, runtime, new AssignmentValidator(), power, configStore, secrets, "0.1.0", log, clock)
        {
            Platform = "win-x64",
            FreeRamMb = 16384,
            FreeDiskGb = 500,
        };
        var doctor = new DoctorRunner(probe, api, secrets, configStore, "0.1.0",
            _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null);
        var control = new ControlAdapter(loop, api, configStore, secrets, probe, "0.1.0", doctor, paths.Logs, new OccipLab.Connector.Http.ApiAddress(new Uri("https://api.example.com")), development: false);
        // The host and the loop share one log, as in production: the test reads both through the fake.
        var host = new ConnectorHost(
            paths, secrets, new HttpClient(), loop, control, withPipe ? new FakeCallerResolver() : null,
            log, new FakeMetrics());
        control.StopHost = host.RequestStop; // as the composition root does
        _control = control;
        return (host, loop, clock, secrets, log);
    }

    private ControlAdapter? _control;

    private sealed class FakeCallerResolver : ICallerResolver
    {
        public CallerKind Resolve(System.IO.Pipes.NamedPipeServerStream pipe) => CallerKind.Interactive;
    }

    [Fact]
    public async Task An_unpaired_host_runs_until_stopped_and_stops_cleanly()
    {
        var (host, _, clock, _, log) = BuildHost(paired: false, withPipe: false);
        using var cts = new CancellationTokenSource();

        var runTask = host.RunAsync(cts.Token);
        // The unpaired loop returns at once; the host keeps running until the stop.
        await WaitUntilAsync(() => log.All.Any(l => l.Contains("not paired")));

        cts.Cancel();
        var finished = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(runTask, finished);
        await runTask;
        await host.DisposeAsync();
        Assert.Contains(log.All, l => l.Contains("the connector has stopped"));
    }

    [Fact]
    public async Task Shutdown_through_the_control_ends_the_host_without_a_token_and_logs_the_stop()
    {
        var (host, _, _, _, log) = BuildHost(paired: false, withPipe: false);
        using var never = new CancellationTokenSource();

        var runTask = host.RunAsync(never.Token);
        await WaitUntilAsync(() => log.All.Any(l => l.Contains("not paired")));

        await _control!.ShutdownAsync(CancellationToken.None);

        var finished = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(runTask, finished);
        await runTask;
        await host.DisposeAsync();
        Assert.Contains(log.All, l => l.Contains("the connector has stopped"));
    }

    [Fact]
    public async Task A_host_started_unpaired_starts_working_once_a_credential_appears()
    {
        var (host, _, clock, secrets, log) = BuildHost(paired: false, withPipe: false);
        using var cts = new CancellationTokenSource();

        var runTask = host.RunAsync(cts.Token);
        await WaitUntilAsync(() => log.All.Any(l => l.Contains("not paired")));

        // Pairing through the pipe stores the credential; the host notices it without a restart.
        secrets.Credential = new Secret("cvfc_PL1.AG1.x");
        var deadline = Environment.TickCount64 + 15000;
        while (!log.All.Any(l => l.Contains("the work loop is running")))
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the host did not start the loop after pairing: " + string.Join(" / ", log.All));
            }

            await Task.Delay(50);
        }

        cts.Cancel();
        while (!runTask.IsCompleted)
        {
            if (Environment.TickCount64 > deadline + 10000)
            {
                throw new TimeoutException("the host did not stop in time");
            }

            clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(5);
        }

        await runTask;
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_paired_host_stops_when_the_token_fires()
    {
        var (host, _, clock, _, log) = BuildHost(paired: true, withPipe: false);
        using var cts = new CancellationTokenSource();

        var runTask = host.RunAsync(cts.Token);
        await WaitUntilAsync(() => log.All.Any(l => l.Contains("the work loop is running")));

        cts.Cancel();
        // The loop's waits run on the fake clock: move it until the stop is done.
        var deadline = Environment.TickCount64 + 10000;
        while (!runTask.IsCompleted)
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the host did not stop in time");
            }

            clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(5);
        }

        await runTask;
        await host.DisposeAsync();
        Assert.Contains(log.All, l => l.Contains("the connector has stopped"));
    }

    [Fact]
    public async Task A_key_file_is_refused_without_dev()
    {
        var keyFile = Path.Combine(_folder, "keys.txt");
        File.WriteAllText(keyFile, Convert.ToBase64String(new byte[32]));

        var options = new HostOptions(false, false, null, keyFile, new FakePaths(_folder), null);
        await Assert.ThrowsAsync<HostStartException>(() => ConnectorHost.CreateAsync(options, CancellationToken.None));
    }

    [Fact]
    public async Task An_http_address_is_refused_without_dev()
    {
        var options = new HostOptions(false, false, "http://localhost:8000", null, new FakePaths(_folder), null);
        await Assert.ThrowsAsync<UsageException>(() => ConnectorHost.CreateAsync(options, CancellationToken.None));
    }

    [Fact]
    public async Task An_http_address_is_accepted_with_dev()
    {
        var options = new HostOptions(false, true, "http://localhost:8000", null, new FakePaths(_folder), null);
        var host = await ConnectorHost.CreateAsync(options, CancellationToken.None);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_start_without_a_release_key_says_so_in_the_log()
    {
        var paths = new FakePaths(_folder);
        // A developer's empty key file stands for a connector with no release key built in.
        var keyFile = Path.Combine(_folder, "no-keys.txt");
        File.WriteAllText(keyFile, string.Empty);
        var options = new HostOptions(false, true, null, keyFile, paths, null);
        var host = await ConnectorHost.CreateAsync(options, CancellationToken.None);
        await host.DisposeAsync();

        var logText = File.ReadAllText(Path.Combine(paths.Logs, Defaults.LogFileName));
        Assert.Contains("no release key is built into this connector", logText);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the condition did not hold in time");
            }

            await Task.Delay(5);
        }
    }
}
