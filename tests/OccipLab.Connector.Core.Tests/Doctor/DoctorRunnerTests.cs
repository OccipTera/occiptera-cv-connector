using OccipLab.Connector.Api;
using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Doctor;

namespace OccipLab.Connector.Core.Tests.Doctor;

public sealed class FakeSelfTest : ISelfTest
{
    public bool Result { get; set; } = true;

    public int Calls { get; private set; }

    public Task<bool> RunAsync(string role, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Result);
    }
}

public class DoctorRunnerTests
{
    private readonly FakeGpuProbe _probe = new();
    private readonly FakeConnectorApi _api = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly FakeConfigStore _configStore = new();
    private readonly FakeSelfTest _selfTest = new();

    private DoctorRunner Doctor(Func<string, Task<long>>? disk = null, Func<string, string, Task<bool>>? bundles = null) =>
        new(
            _probe,
            _api,
            _secrets,
            _configStore,
            "0.1.0",
            disk ?? (_ => Task.FromResult(100L * 1024 * 1024 * 1024)),
            bundles ?? ((_, _) => Task.FromResult(true)),
            _selfTest);

    private static HeartbeatResponse OkHeartbeat() =>
        new("0.1.0", 25, 30, false, null, ["tracking.run"], new Dictionary<string, string> { ["tracking"] = "1.0.0" });

    [Fact]
    public async Task Everything_passing_gives_exit_code_zero()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _secrets.Credential = new OccipLab.Connector.Security.Secret("cvfc_PL1.AG1.x");
        _api.HeartbeatAnswer = _ => OkHeartbeat();

        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        Assert.All(checks, c => Assert.True(c.Passed));
        Assert.Equal(0, DoctorRunner.ExitCode(checks));
    }

    [Fact]
    public async Task A_missing_driver_fails_the_driver_check_with_a_fix()
    {
        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        var driver = checks.Single(c => c.Name == "the NVIDIA driver");
        Assert.False(driver.Passed);
        Assert.NotNull(driver.Fix);
        Assert.Equal(1, DoctorRunner.ExitCode(checks));
    }

    [Fact]
    public async Task An_old_driver_fails_the_driver_check()
    {
        _probe.Gpus.Add(new GpuInfo(0, "GPU-1", "NVIDIA RTX", 24576, 20000, "8.6", "535.100"));
        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        Assert.False(checks.Single(c => c.Name == "the NVIDIA driver").Passed);
    }

    [Fact]
    public async Task No_free_disk_fails_the_disk_checks()
    {
        var checks = await Doctor(disk: _ => Task.FromResult(0L)).RunAllAsync(CancellationToken.None);
        Assert.False(checks.Single(c => c.Name == "disk space for the scratch folder").Passed);
        Assert.False(checks.Single(c => c.Name == "disk space for the bundles").Passed);
    }

    [Fact]
    public async Task An_unpaired_machine_fails_the_api_and_credential_checks()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        Assert.False(checks.Single(c => c.Name == "the API").Passed);
        Assert.False(checks.Single(c => c.Name == "the credential").Passed);
        Assert.Empty(_api.Heartbeats);
    }

    [Fact]
    public async Task An_unreachable_api_fails_the_later_checks_but_they_still_run()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _secrets.Credential = new OccipLab.Connector.Security.Secret("cvfc_PL1.AG1.x");
        _api.HeartbeatError = new ConnectorApiException(0, "http.unreachable", "the API could not be reached");

        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        Assert.False(checks.Single(c => c.Name == "the API").Passed);
        Assert.False(checks.Single(c => c.Name == "the credential").Passed);
        Assert.False(checks.Single(c => c.Name == "the connector version").Passed);
        Assert.False(checks.Single(c => c.Name == "the bundles").Passed);
        Assert.Equal(1, DoctorRunner.ExitCode(checks));
    }

    [Fact]
    public async Task A_revoked_credential_fails_the_credential_check()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _secrets.Credential = new OccipLab.Connector.Security.Secret("cvfc_PL1.AG1.x");
        _api.HeartbeatAnswer = _ => OkHeartbeat() with { Revoked = true };

        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        var credential = checks.Single(c => c.Name == "the credential");
        Assert.False(credential.Passed);
        Assert.Contains("revoked", credential.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_update_required_answer_fails_the_version_check_with_the_minimum()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _secrets.Credential = new OccipLab.Connector.Security.Secret("cvfc_PL1.AG1.x");
        _api.HeartbeatAnswer = _ => OkHeartbeat() with { MinConnectorVersion = "0.2.0", Message = "update_required" };

        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        var version = checks.Single(c => c.Name == "the connector version");
        Assert.False(version.Passed);
        Assert.Contains("0.2.0", version.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_bundle_fails_the_bundle_check()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _secrets.Credential = new OccipLab.Connector.Security.Secret("cvfc_PL1.AG1.x");
        _api.HeartbeatAnswer = _ => OkHeartbeat();

        var checks = await Doctor(bundles: (role, version) => Task.FromResult(role != "tracking")).RunAllAsync(CancellationToken.None);
        Assert.False(checks.Single(c => c.Name == "the bundles").Passed);
    }

    [Fact]
    public async Task The_self_test_runs_only_when_the_bundles_are_present()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _secrets.Credential = new OccipLab.Connector.Security.Secret("cvfc_PL1.AG1.x");
        _api.HeartbeatAnswer = _ => OkHeartbeat();

        var checks = await Doctor(bundles: (_, _) => Task.FromResult(false)).RunAllAsync(CancellationToken.None);
        Assert.Equal(0, _selfTest.Calls);
        Assert.DoesNotContain(checks, c => c.Name == "the CUDA self-test");

        _api.Heartbeats.Clear();
        var allPresent = await Doctor().RunAllAsync(CancellationToken.None);
        Assert.Equal(1, _selfTest.Calls);
        Assert.Contains(allPresent, c => c.Name == "the CUDA self-test");
    }

    [Fact]
    public async Task A_failing_self_test_fails_the_run()
    {
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _secrets.Credential = new OccipLab.Connector.Security.Secret("cvfc_PL1.AG1.x");
        _api.HeartbeatAnswer = _ => OkHeartbeat();
        _selfTest.Result = false;

        var checks = await Doctor().RunAllAsync(CancellationToken.None);
        Assert.Equal(1, DoctorRunner.ExitCode(checks));
        Assert.False(checks.Single(c => c.Name == "the CUDA self-test").Passed);
    }

    [Fact]
    public async Task A_failing_check_does_not_stop_the_later_ones()
    {
        // No driver, no disk, unpaired: every check still runs and reports.
        var checks = await Doctor(disk: _ => Task.FromResult(0L)).RunAllAsync(CancellationToken.None);
        Assert.Contains(checks, c => c.Name == "the NVIDIA driver");
        Assert.Contains(checks, c => c.Name == "disk space for the scratch folder");
        Assert.Contains(checks, c => c.Name == "the API");
        Assert.Contains(checks, c => c.Name == "the credential");
        Assert.Contains(checks, c => c.Name == "the connector version");
        Assert.Contains(checks, c => c.Name == "the bundles");
    }
}
