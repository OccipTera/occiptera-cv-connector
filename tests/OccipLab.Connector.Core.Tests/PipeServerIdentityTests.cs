using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform.Ipc;
using OccipLab.Connector.Service;
using OccipLab.Connector.Legacy;
using OccipLab.Connector.Paths;

namespace OccipLab.Connector.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class PipeServerIdentityTests
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Service = new("S-1-5-80-1-2-3-4-5");
    private static readonly SecurityIdentifier Me = new("S-1-5-21-1-2-3-1001");
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Stranger = new("S-1-5-21-1-2-3-1002");

    [Fact]
    public void The_connectors_own_identities_are_trusted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(PipeServerPolicy.IsTrusted(System, System, Service, Me, Admins));
        Assert.True(PipeServerPolicy.IsTrusted(Service, System, Service, Me, Admins));
        Assert.True(PipeServerPolicy.IsTrusted(Me, System, Service, Me, Admins));
        Assert.True(PipeServerPolicy.IsTrusted(Admins, System, Service, Me, Admins));
    }

    [Fact]
    public void Another_ordinary_user_answering_on_the_pipe_is_not_trusted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(PipeServerPolicy.IsTrusted(Stranger, System, Service, Me, Admins));
    }

    [Fact]
    public void The_old_service_identity_is_not_trusted_and_the_new_one_is()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var current = DataFolderSecurity.ServiceSid(ScCommands.ServiceName);
        var old = DataFolderSecurity.ServiceSid(LegacyInstall.ServiceName);
        Assert.NotEqual(current, old);
        Assert.True(PipeServerPolicy.IsTrusted(current, System, current, Me, Admins));
        Assert.False(PipeServerPolicy.IsTrusted(old, System, current, Me, Admins));
    }

    private sealed class Control : IConnectorControl
    {
        public int Calls { get; private set; }

        public Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new StatusDto(ConnectorState.Idle, "Desk PC", null, true, false, null, [], null, null, null, "0.1.0"));
        }

        public Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken) =>
            Task.FromResult(new PairOutcome(true, null, machineName));

        public Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken) => Task.FromResult(new UnpairOutcome(true, "done"));

        public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CheckResult>>([]);

        public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken) => Task.FromResult("C:\\logs");

        public Task ShutdownAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Caller : ICallerResolver
    {
        public CallerKind Resolve(NamedPipeServerStream pipe) => CallerKind.Interactive;
    }

    [Fact]
    public async Task A_client_talks_to_the_real_server_of_its_own_account()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await RunAgainstRealServerAsync();
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunAgainstRealServerAsync()
    {
        var name = "OccipLabConnectorTest-" + Guid.NewGuid().ToString("N");
        var control = new Control();
        var server = new NamedPipeControlServer(name, new ControlDispatcher(control), new Caller());
        using var stop = new CancellationTokenSource();
        var run = server.RunAsync(stop.Token);

        var answer = await NamedPipeControlClient.CallAsync(name, "{\"op\":\"status\"}", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Contains("\"ok\":true", answer, StringComparison.Ordinal);
        Assert.Equal(1, control.Calls);
        stop.Cancel();
        await run;
    }

    [Fact]
    public async Task A_request_is_answered_when_the_caller_is_identified_by_the_real_windows_resolver()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await RunWithRealResolverAsync();
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunWithRealResolverAsync()
    {
        // The fake resolvers of the other tests hid a real bug: Windows can only name a pipe's client after the server has read from it.
        var name = "OccipLabConnectorTest-" + Guid.NewGuid().ToString("N");
        var control = new Control();
        var server = new NamedPipeControlServer(name, new ControlDispatcher(control), new WindowsCallerResolver());
        using var stop = new CancellationTokenSource();
        var run = server.RunAsync(stop.Token);

        var answer = await NamedPipeControlClient.CallAsync(name, "{\"op\":\"status\"}", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Contains("\"ok\":true", answer, StringComparison.Ordinal);
        Assert.Equal(1, control.Calls);
        stop.Cancel();
        await run;
    }

    [Fact]
    public async Task A_server_that_finds_its_pipe_name_taken_says_so_instead_of_listening()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await RunAgainstSquatterAsync();
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunAgainstSquatterAsync()
    {
        var name = "OccipLabConnectorTest-" + Guid.NewGuid().ToString("N");
        await using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var server = new NamedPipeControlServer(name, new ControlDispatcher(new Control()), new Caller());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => server.RunAsync(CancellationToken.None));

        Assert.Contains("already taken", ex.Message, StringComparison.Ordinal);
    }
}
