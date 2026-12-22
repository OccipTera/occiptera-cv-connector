using System.Text.Json;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Core.Tests;

/// <summary>
/// The operations the connector's window adds (design 25 section 4.4): argument shapes are checked before the service is asked, and the service's own
/// refusal reaches the person as a sentence.
/// </summary>
public sealed class ControlWindowOperationsTests
{
    private const string Attempt = "01J0000000000000000000ABCD";
    private const string Gpu = "GPU-5f1c2b3a-0000-4000-8000-000000000001";

    private sealed class RecordingControl : IConnectorControl
    {
        public List<string> Calls { get; } = [];

        public HashSet<string> Runs { get; } = [Attempt];

        public Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new StatusDto(ConnectorState.Idle, "Desk PC", null, true, false, null, [], null, null, null, "0.1.0"));

        public Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken) => Task.FromResult(false);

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

        public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) =>
            throw new ControlRefusedException("A job is waiting for this download, so it cannot be stopped.");

        public Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken) =>
            Task.FromResult(new PairOutcome(true, null, machineName));

        public Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken) => Task.FromResult(new UnpairOutcome(true, "done"));

        public Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CheckResult>>([]);

        public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken) => Task.FromResult("C:\\logs");

        public Task ShutdownAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private Task Record(string call, string role)
        {
            Calls.Add($"{call}:{role}");
            return Task.CompletedTask;
        }
    }

    private static string Line(string op, object? args) => JsonSerializer.Serialize(new { op, args }, PipeJson.Options);

    private static async Task<JsonElement> AskAsync(RecordingControl control, string line, CallerKind caller = CallerKind.Interactive) =>
        JsonDocument.Parse(await new ControlDispatcher(control).HandleAsync(line, caller, CancellationToken.None)).RootElement;

    [Fact]
    public async Task Stop_run_stops_the_named_run_and_force_is_passed_on()
    {
        var control = new RecordingControl();
        var plain = await AskAsync(control, Line("stopRun", new { attemptId = Attempt }));
        Assert.True(plain.GetProperty("data").GetProperty("stopped").GetBoolean());
        await AskAsync(control, Line("stopRun", new { attemptId = Attempt, force = true }));
        await AskAsync(control, Line("stopRun", new { attemptId = Attempt, force = false }));
        Assert.Equal([$"stopRun:{Attempt}:False", $"stopRun:{Attempt}:True", $"stopRun:{Attempt}:False"], control.Calls);
    }

    [Fact]
    public async Task A_run_the_service_does_not_hold_is_refused_in_words_and_nothing_is_stopped()
    {
        var control = new RecordingControl();
        var answer = await AskAsync(control, Line("stopRun", new { attemptId = "01J0000000000000000000ZZZZ" }));
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("That job is no longer running here.", answer.GetProperty("error").GetString());
        Assert.Empty(control.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("a/b")]
    [InlineData("..\\x")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZABCDEFGHIJKLMNOPQRSTUVWXYZABCDEFGHIJKLMN")] // 65 characters
    public async Task A_stop_run_with_a_bad_attempt_id_is_refused_before_the_service_is_asked(string attemptId)
    {
        var control = new RecordingControl { Runs = { attemptId } };
        var answer = await AskAsync(control, Line("stopRun", new { attemptId }));
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Empty(control.Calls);
    }

    [Theory]
    [InlineData("{\"op\":\"stopRun\"}")]
    [InlineData("{\"op\":\"stopRun\",\"args\":{}}")]
    [InlineData("{\"op\":\"stopRun\",\"args\":{\"attemptId\":42}}")]
    [InlineData("{\"op\":\"stopRun\",\"args\":{\"attemptId\":\"01J0000000000000000000ABCD\",\"force\":\"yes\"}}")]
    [InlineData("{\"op\":\"stopRun\",\"args\":{\"attemptId\":\"01J0000000000000000000ABCD\",\"force\":1}}")]
    [InlineData("{\"op\":\"setGpuEnabled\",\"args\":{\"uuid\":\"GPU-5f1c2b3a-0000-4000-8000-000000000001\"}}")]
    [InlineData("{\"op\":\"setGpuEnabled\",\"args\":{\"uuid\":\"GPU-5f1c2b3a-0000-4000-8000-000000000001\",\"enabled\":\"false\"}}")]
    [InlineData("{\"op\":\"setGpuEnabled\",\"args\":{\"uuid\":\"GPU-5f1c2b3a-0000-4000-8000-000000000001\",\"enabled\":0}}")]
    [InlineData("{\"op\":\"setGpuEnabled\",\"args\":{\"uuid\":\"GPU-short\",\"enabled\":true}}")]
    [InlineData("{\"op\":\"setGpuEnabled\",\"args\":{\"uuid\":\"gpu-5f1c2b3a-0000-4000-8000-000000000001\",\"enabled\":true}}")]
    [InlineData("{\"op\":\"setGpuEnabled\",\"args\":{\"uuid\":\"GPU-5f1c2b3a-0000-4000-8000-00000000000g\",\"enabled\":true}}")]
    [InlineData("{\"op\":\"setGpuEnabled\",\"args\":{\"enabled\":true}}")]
    [InlineData("{\"op\":\"runtimeDownload\",\"args\":{}}")]
    [InlineData("{\"op\":\"runtimeDownload\",\"args\":{\"role\":\"Tracking\"}}")]
    [InlineData("{\"op\":\"runtimePause\",\"args\":{\"role\":\"a b\"}}")]
    [InlineData("{\"op\":\"runtimeResume\",\"args\":{\"role\":\"under_score\"}}")]
    [InlineData("{\"op\":\"runtimeStop\",\"args\":{\"role\":\"abcdefghijklmnopqrstuvwxyz0123456\"}}")] // 33 characters
    [InlineData("{\"op\":\"runtimeStop\",\"args\":{\"role\":7}}")]
    public async Task Arguments_that_are_not_valid_are_refused_before_anything_acts(string line)
    {
        var control = new RecordingControl();
        var answer = await AskAsync(control, line);
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("error").GetString()));
        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task Set_gpu_enabled_passes_the_uuid_and_the_boolean_on()
    {
        var control = new RecordingControl();
        Assert.True((await AskAsync(control, Line("setGpuEnabled", new { uuid = Gpu, enabled = false }))).GetProperty("ok").GetBoolean());
        await AskAsync(control, Line("setGpuEnabled", new { uuid = Gpu, enabled = true }));
        Assert.Equal([$"setGpuEnabled:{Gpu}:False", $"setGpuEnabled:{Gpu}:True"], control.Calls);
    }

    [Fact]
    public async Task The_runtime_operations_pass_the_role_on_and_the_services_refusal_is_a_sentence()
    {
        var control = new RecordingControl();
        await AskAsync(control, Line("runtimeDownload", new { role = "tracking" }));
        await AskAsync(control, Line("runtimePause", new { role = "training-gpu" }));
        await AskAsync(control, Line("runtimeResume", new { role = "tracking" }));
        var refused = await AskAsync(control, Line("runtimeStop", new { role = "tracking" }));
        Assert.Equal(["runtimeDownload:tracking", "runtimePause:training-gpu", "runtimeResume:tracking"], control.Calls);
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("A job is waiting for this download, so it cannot be stopped.", refused.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("stopRun", "{\"attemptId\":\"01J0000000000000000000ABCD\"}")]
    [InlineData("setGpuEnabled", "{\"uuid\":\"GPU-5f1c2b3a-0000-4000-8000-000000000001\",\"enabled\":false}")]
    [InlineData("runtimeDownload", "{\"role\":\"tracking\"}")]
    [InlineData("runtimePause", "{\"role\":\"tracking\"}")]
    [InlineData("runtimeResume", "{\"role\":\"tracking\"}")]
    [InlineData("runtimeStop", "{\"role\":\"tracking\"}")]
    public async Task A_caller_that_is_not_signed_in_at_the_machine_reaches_none_of_them(string op, string args)
    {
        var control = new RecordingControl();
        var answer = await AskAsync(control, "{\"op\":\"" + op + "\",\"args\":" + args + "}", CallerKind.Other);
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Empty(control.Calls);
    }

    [Fact]
    public void The_contract_uses_only_plain_types_so_a_Linux_window_can_reuse_it()
    {
        // design 25 section 12.6: the pipe's types name no Windows API.
        string[] windowsOnly = ["System.Windows", "Microsoft.Win32", "System.Drawing", "System.Management", "System.Security.Principal", "PipeSecurity"];
        var contractTypes = typeof(IConnectorControl).Assembly.GetTypes()
            .Where(t => t.Namespace == "OccipLab.Connector.Ipc");
        foreach (var type in contractTypes)
        {
            var referenced = type.GetProperties().Select(p => p.PropertyType)
                .Concat(type.GetMethods().SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)))
                .Concat(type.GetConstructors().SelectMany(c => c.GetParameters().Select(p => p.ParameterType)));
            foreach (var used in referenced)
            {
                Assert.DoesNotContain(windowsOnly, name => (used.FullName ?? string.Empty).StartsWith(name, StringComparison.Ordinal));
            }

            Assert.DoesNotContain(type.CustomAttributes, a => a.AttributeType.Name == "SupportedOSPlatformAttribute");
        }
    }
}
