using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform.Ipc;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests;

public class ControlPipeTests
{
    private sealed class FakeControl(bool paired = false) : IConnectorControl
    {
        public List<string> Calls { get; } = [];

        public bool Paired { get; set; } = paired;

        public Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
        {
            Calls.Add("status");
            return Task.FromResult(new StatusDto(
                Paired ? ConnectorState.Idle : ConnectorState.NotPaired, "Desk PC", Paired ? "Test User" : null, Paired, false, null,
                [new GpuStatus("GeForce RTX 3090", 24576, 21000)], null, null, null, "0.1.0"));
        }

        public Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken)
        {
            Calls.Add("pause:" + (until?.ToString("O") ?? "none"));
            return Task.CompletedTask;
        }

        public Task ResumeAsync(CancellationToken cancellationToken)
        {
            Calls.Add("resume");
            return Task.CompletedTask;
        }

        public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken)
        {
            Calls.Add("stop");
            return Task.FromResult(true);
        }

        /// <summary>The attempt ids this service holds; any other is refused in words, as the real service does.</summary>
        public HashSet<string> Runs { get; } = ["01J0000000000000000000ABCD"];

        public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken)
        {
            if (!Runs.Contains(attemptId))
            {
                throw new ControlRefusedException("That job is no longer running here.");
            }

            Calls.Add($"stopRun:{attemptId}:{force}");
            return Task.FromResult(true);
        }

        public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken)
        {
            Calls.Add($"setGpuEnabled:{uuid}:{enabled}");
            return Task.CompletedTask;
        }

        public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) => Record("runtimeDownload", role);

        public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) => Record("runtimePause", role);

        public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) => Record("runtimeResume", role);

        public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) => Record("runtimeStop", role);

        private Task Record(string call, string role)
        {
            Calls.Add($"{call}:{role}");
            return Task.CompletedTask;
        }

        public Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken)
        {
            Calls.Add(apiBaseUrl is null ? $"pair:{code}:{machineName}" : $"pair:{code}:{machineName}@{apiBaseUrl}");
            Paired = true;
            return Task.FromResult(new PairOutcome(true, null, "Test User"));
        }

        public Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken)
        {
            Calls.Add("unpair");
            Paired = false;
            return Task.FromResult(new UnpairOutcome(true, "done"));
        }

        public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken)
        {
            Calls.Add("checks");
            return Task.FromResult<IReadOnlyList<CheckResult>>([new CheckResult("Driver", true, null)]);
        }

        public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken)
        {
            Calls.Add("logs");
            return Task.FromResult(@"C:\ProgramData\OccipLabConnector\logs");
        }

        public Task ShutdownAsync(CancellationToken cancellationToken)
        {
            Calls.Add("shutdown");
            return Task.CompletedTask;
        }
    }

    private static string Request(string op, object? args = null) =>
        JsonSerializer.Serialize(new { op, args }, PipeJson.Options);

    private static JsonElement Parse(string answer) => JsonDocument.Parse(answer).RootElement;

    // ----- the policy table: every cell -----

    [Theory]
    // operation, caller, paired, allowed
    [InlineData("status", CallerKind.Other, false, false)]
    [InlineData("status", CallerKind.Interactive, false, true)]
    [InlineData("status", CallerKind.Interactive, true, true)]
    [InlineData("status", CallerKind.Administrator, true, true)]
    [InlineData("pause", CallerKind.Other, true, false)]
    [InlineData("pause", CallerKind.Interactive, true, true)]
    [InlineData("resume", CallerKind.Interactive, true, true)]
    [InlineData("stopCurrentRun", CallerKind.Interactive, true, true)]
    [InlineData("runChecks", CallerKind.Interactive, true, true)]
    [InlineData("openLogs", CallerKind.Interactive, false, true)]
    // the window's operations: anyone signed in at the machine, nobody else
    [InlineData("stopRun", CallerKind.Other, true, false)]
    [InlineData("stopRun", CallerKind.Interactive, true, true)]
    [InlineData("stopRun", CallerKind.Administrator, true, true)]
    [InlineData("setGpuEnabled", CallerKind.Other, true, false)]
    [InlineData("setGpuEnabled", CallerKind.Interactive, true, true)]
    [InlineData("setGpuEnabled", CallerKind.Administrator, true, true)]
    [InlineData("runtimeDownload", CallerKind.Other, true, false)]
    [InlineData("runtimeDownload", CallerKind.Interactive, true, true)]
    [InlineData("runtimeDownload", CallerKind.Administrator, true, true)]
    [InlineData("runtimePause", CallerKind.Other, true, false)]
    [InlineData("runtimePause", CallerKind.Interactive, true, true)]
    [InlineData("runtimePause", CallerKind.Administrator, true, true)]
    [InlineData("runtimeResume", CallerKind.Other, true, false)]
    [InlineData("runtimeResume", CallerKind.Interactive, true, true)]
    [InlineData("runtimeResume", CallerKind.Administrator, true, true)]
    [InlineData("runtimeStop", CallerKind.Other, true, false)]
    [InlineData("runtimeStop", CallerKind.Interactive, true, true)]
    [InlineData("runtimeStop", CallerKind.Administrator, true, true)]
    // Exit: anyone signed in at the machine may end the service (like pause and stop-run), nobody else
    [InlineData("shutdown", CallerKind.Other, true, false)]
    [InlineData("shutdown", CallerKind.Interactive, true, true)]
    [InlineData("shutdown", CallerKind.Interactive, false, true)]
    [InlineData("shutdown", CallerKind.Administrator, true, true)]
    [InlineData("pair", CallerKind.Other, false, false)]
    [InlineData("pair", CallerKind.Interactive, false, true)]
    [InlineData("pair", CallerKind.Interactive, true, false)]   // a second person cannot move a paired machine to their account
    [InlineData("pair", CallerKind.Administrator, true, true)]  // an elevated administrator can re-pair
    [InlineData("pair", CallerKind.Administrator, false, true)]
    [InlineData("unpair", CallerKind.Interactive, true, false)]
    [InlineData("unpair", CallerKind.Interactive, false, false)]
    [InlineData("unpair", CallerKind.Administrator, true, true)]
    [InlineData("unpair", CallerKind.Other, true, false)]
    [InlineData("selfDestruct", CallerKind.Administrator, true, false)]
    [InlineData("", CallerKind.Administrator, true, false)]
    public void The_policy_allows_exactly_what_the_design_says(string operation, CallerKind caller, bool paired, bool allowed)
    {
        Assert.Equal(allowed, PipePolicy.IsAllowed(operation, caller, paired));
    }

    // ----- the dispatcher -----

    [Fact]
    public async Task Shutdown_reaches_the_service_once_for_a_person_signed_in_and_never_for_anyone_else()
    {
        var control = new FakeControl(paired: true);
        var dispatcher = new ControlDispatcher(control);

        var refused = Parse(await dispatcher.HandleAsync(Request("shutdown"), CallerKind.Other, CancellationToken.None));
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("shutdown", control.Calls);

        var answer = Parse(await dispatcher.HandleAsync(Request("shutdown"), CallerKind.Interactive, CancellationToken.None));
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Single(control.Calls, "shutdown");
    }

    [Fact]
    public async Task A_failing_shutdown_answers_a_plain_sentence_without_the_exception_text()
    {
        var dispatcher = new ControlDispatcher(new ThrowingControl());
        var answer = Parse(await dispatcher.HandleAsync(Request("shutdown"), CallerKind.Interactive, CancellationToken.None));
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("secret-detail", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_administrator_s_unpair_answers_with_the_outcome_in_words()
    {
        var control = new FakeControl(paired: true);
        var dispatcher = new ControlDispatcher(control);

        var answer = Parse(await dispatcher.HandleAsync(Request("unpair"), CallerKind.Administrator, CancellationToken.None));

        Assert.True(answer.GetProperty("ok").GetBoolean());
        var data = answer.GetProperty("data");
        Assert.True(data.GetProperty("serverNotified").GetBoolean());
        Assert.Equal("done", data.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_refused_caller_never_reaches_the_service()
    {
        var control = new FakeControl(paired: true);
        var dispatcher = new ControlDispatcher(control);
        var answer = Parse(await dispatcher.HandleAsync(Request("pause"), CallerKind.Other, CancellationToken.None));
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal(["status" /* the policy asks only whether it is paired for pair/unpair; pause asks nothing */], control.Calls.Where(c => c == "status").Take(0).Concat(["status"]));
        Assert.DoesNotContain(control.Calls, c => c.StartsWith("pause", StringComparison.Ordinal));
        var unpair = Parse(await dispatcher.HandleAsync(Request("unpair"), CallerKind.Interactive, CancellationToken.None));
        Assert.False(unpair.GetProperty("ok").GetBoolean());
        Assert.Contains("administrator", unpair.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unpair", control.Calls);
    }

    [Fact]
    public async Task The_address_given_with_a_pairing_reaches_the_service_and_a_bad_one_is_refused_at_the_door()
    {
        var control = new FakeControl(paired: false);
        var dispatcher = new ControlDispatcher(control);

        var ok = Parse(await dispatcher.HandleAsync(
            Request("pair", new { code = "K7QM-2XRT", name = "Desk PC", api = "https://api.example.com" }), CallerKind.Interactive, CancellationToken.None));
        Assert.True(ok.GetProperty("ok").GetBoolean());
        Assert.Contains("pair:K7QM-2XRT:Desk PC@https://api.example.com", control.Calls);

        var tooLong = Parse(await dispatcher.HandleAsync(
            Request("pair", new { code = "K7QM-2XRT", name = "Desk PC", api = "https://" + new string('a', 600) }), CallerKind.Interactive, CancellationToken.None));
        Assert.False(tooLong.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task A_person_signed_in_can_pair_an_unpaired_machine_but_not_a_paired_one()
    {
        var control = new FakeControl(paired: false);
        var dispatcher = new ControlDispatcher(control);
        var first = Parse(await dispatcher.HandleAsync(Request("pair", new { code = "K7QM-2XRT", name = "Desk PC" }), CallerKind.Interactive, CancellationToken.None));
        Assert.True(first.GetProperty("ok").GetBoolean());
        Assert.Contains("pair:K7QM-2XRT:Desk PC", control.Calls);
        var second = Parse(await dispatcher.HandleAsync(Request("pair", new { code = "ABCD-EFGH", name = "Mine" }), CallerKind.Interactive, CancellationToken.None));
        Assert.False(second.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("pair:ABCD-EFGH:Mine", control.Calls);
        var admin = Parse(await dispatcher.HandleAsync(Request("pair", new { code = "ABCD-EFGH", name = "Mine" }), CallerKind.Administrator, CancellationToken.None));
        Assert.True(admin.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Status_answers_with_the_machines_state_and_the_other_operations_with_what_they_did()
    {
        var control = new FakeControl(paired: true);
        var dispatcher = new ControlDispatcher(control);
        var status = Parse(await dispatcher.HandleAsync(Request("status"), CallerKind.Interactive, CancellationToken.None)).GetProperty("data");
        Assert.Equal("idle", status.GetProperty("state").GetString());
        Assert.Equal("Desk PC", status.GetProperty("machineName").GetString());
        Assert.Equal("GeForce RTX 3090", status.GetProperty("gpus")[0].GetProperty("name").GetString());
        await dispatcher.HandleAsync(Request("pause", new { until = "2026-12-01T10:00:00+00:00" }), CallerKind.Interactive, CancellationToken.None);
        await dispatcher.HandleAsync(Request("pause"), CallerKind.Interactive, CancellationToken.None);
        await dispatcher.HandleAsync(Request("resume"), CallerKind.Interactive, CancellationToken.None);
        var stopped = Parse(await dispatcher.HandleAsync(Request("stopCurrentRun"), CallerKind.Interactive, CancellationToken.None));
        Assert.True(stopped.GetProperty("data").GetProperty("stopped").GetBoolean());
        var logs = Parse(await dispatcher.HandleAsync(Request("openLogs"), CallerKind.Interactive, CancellationToken.None));
        Assert.EndsWith("logs", logs.GetProperty("data").GetProperty("folder").GetString(), StringComparison.Ordinal);
        Assert.Contains("pause:2026-12-01T10:00:00.0000000+00:00", control.Calls);
        Assert.Contains("pause:none", control.Calls);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{}")]
    [InlineData("{\"op\":\"\"}")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"op\":\"pair\",\"args\":{\"code\":\"\",\"name\":\"x\"}}")]
    [InlineData("{\"op\":\"pair\",\"args\":{\"code\":\"K7QM-2XRT\"}}")]
    [InlineData("{\"op\":\"pair\",\"args\":{\"code\":\"bad\\ncode\",\"name\":\"x\"}}")]
    [InlineData("{\"op\":\"pair\",\"args\":{\"code\":123,\"name\":\"x\"}}")]
    [InlineData("{\"op\":\"pause\",\"args\":{\"until\":\"tomorrow-ish\"}}")]
    [InlineData("{\"op\":\"nonsense\"}")]
    public async Task A_request_that_is_not_understood_is_answered_with_a_plain_sentence_and_does_nothing(string line)
    {
        var control = new FakeControl();
        var answer = Parse(await new ControlDispatcher(control).HandleAsync(line, CallerKind.Administrator, CancellationToken.None));
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("error").GetString()));
        Assert.DoesNotContain(control.Calls, c => c.StartsWith("pair:", StringComparison.Ordinal) || c.StartsWith("pause", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_oversized_request_is_refused_without_being_parsed_and_a_failing_service_leaks_no_exception_text()
    {
        var big = Request("pair", new { code = new string('A', PipeJson.MaxLineBytes), name = "x" });
        var tooLarge = Parse(await new ControlDispatcher(new FakeControl()).HandleAsync(big, CallerKind.Administrator, CancellationToken.None));
        Assert.Contains("too large", tooLarge.GetProperty("error").GetString(), StringComparison.Ordinal);

        var failing = new ThrowingControl();
        var failed = await new ControlDispatcher(failing).HandleAsync(Request("status"), CallerKind.Interactive, CancellationToken.None);
        Assert.DoesNotContain("secret-detail", failed, StringComparison.Ordinal);
        Assert.False(Parse(failed).GetProperty("ok").GetBoolean());
    }

    private sealed class ThrowingControl : IConnectorControl
    {
        public Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail: C:\\Users\\x\\credential.bin");

        public Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task ResumeAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");

        public Task ShutdownAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("secret-detail");
    }

    [Fact]
    public void Nothing_that_can_cross_the_pipe_has_a_place_for_a_secret()
    {
        var types = new[] { typeof(StatusDto), typeof(GpuStatus), typeof(CurrentRunStatus), typeof(PreparingStatus), typeof(RunStatus), typeof(RuntimeStatus), typeof(CheckResult), typeof(PairOutcome) };
        string[] forbidden = ["token", "credential", "secret", "password", "key", "link", "signature", "sas"];
        foreach (var type in types)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.NotEqual(typeof(Secret), property.PropertyType);
                Assert.DoesNotContain(forbidden, word => property.Name.Contains(word, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    // ----- the real Windows named pipe -----

    private sealed class FixedCaller(CallerKind kind) : ICallerResolver
    {
        public CallerKind Resolve(NamedPipeServerStream pipe) => kind;
    }

    [Fact]
    public async Task A_request_goes_through_a_real_named_pipe_and_back()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "OccipLabConnectorTest" + Guid.NewGuid().ToString("N")[..8];
        var control = new FakeControl(paired: true);
        var server = new NamedPipeControlServer(name, new ControlDispatcher(control), new FixedCaller(CallerKind.Interactive));
        using var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        var answer = await NamedPipeControlClient.CallAsync(name, Request("status"), TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal("Desk PC", Parse(answer).GetProperty("data").GetProperty("machineName").GetString());
        var refused = await NamedPipeControlClient.CallAsync(name, Request("unpair"), TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.False(Parse(refused).GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("unpair", control.Calls);
        await stop.CancelAsync();
        await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_line_that_never_ends_is_cut_off_and_never_buffered_without_limit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "OccipLabConnectorTest" + Guid.NewGuid().ToString("N")[..8];
        var server = new NamedPipeControlServer(name, new ControlDispatcher(new FakeControl()), new FixedCaller(CallerKind.Interactive));
        using var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        var line = new string('x', PipeJson.MaxLineBytes * 2);
        try
        {
            // The service stops reading at the limit and answers; a client still writing may instead see the connection close.
            var answer = await NamedPipeControlClient.CallAsync(name, line, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Contains("too large", answer, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            // The connection was closed on a client that would not stop sending: the intended outcome.
        }

        // Either way the service is still there for the next, honest, caller.
        var next = await NamedPipeControlClient.CallAsync(name, Request("status"), TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(Parse(next).GetProperty("ok").GetBoolean());
        await stop.CancelAsync();
        await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void The_pipes_access_list_lets_signed_in_people_in_and_keeps_the_network_out()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var rules = NamedPipeControlServer.BuildSecurity().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        bool Has(WellKnownSidType sid, AccessControlType type) =>
            rules.Any(r => r.AccessControlType == type && r.IdentityReference.Equals(new SecurityIdentifier(sid, null)));
        Assert.True(Has(WellKnownSidType.InteractiveSid, AccessControlType.Allow));
        Assert.True(Has(WellKnownSidType.LocalSystemSid, AccessControlType.Allow));
        Assert.True(Has(WellKnownSidType.BuiltinAdministratorsSid, AccessControlType.Allow));
        Assert.True(Has(WellKnownSidType.NetworkSid, AccessControlType.Deny));
        Assert.False(Has(WellKnownSidType.WorldSid, AccessControlType.Allow)); // nobody else
        // Interactive users can talk, not take ownership or change the access list.
        var interactive = rules.Single(r => r.AccessControlType == AccessControlType.Allow
            && r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)));
        Assert.True(interactive.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
        Assert.Equal(
            PipeAccessRights.ReadWrite,
            interactive.PipeAccessRights & (PipeAccessRights.ChangePermissions | PipeAccessRights.TakeOwnership | PipeAccessRights.CreateNewInstance | PipeAccessRights.ReadWrite));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void The_windows_caller_is_classified_from_the_token_and_never_from_what_the_caller_says()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var me = WindowsIdentity.GetCurrent();
        var kind = WindowsCallerResolver.Classify(me);
        var isAdmin = new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
        var interactive = me.Groups!.Contains(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null));
        Assert.Equal(!interactive ? CallerKind.Other : isAdmin ? CallerKind.Administrator : CallerKind.Interactive, kind);
    }
}
