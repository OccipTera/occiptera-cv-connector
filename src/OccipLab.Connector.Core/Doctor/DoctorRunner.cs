using OccipLab.Connector.Api;
using OccipLab.Connector.Config;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Doctor;

/// <summary>A short CUDA self-test with a bundle. The connector only declares and runs it; the implementation comes with the runtime.</summary>
public interface ISelfTest
{
    Task<bool> RunAsync(string role, CancellationToken cancellationToken);
}

/// <summary>One doctor check: its name, whether it passed, and a one-line fix when it did not (04 section 2).</summary>
public sealed record DoctorCheck(string Name, bool Passed, string? Fix);

/// <summary>
/// The <c>doctor</c> checks (04 section 2), in order: the NVIDIA driver, disk space, the API, the credential, the connector version
/// and the bundles. A failing check never stops the later ones; the exit code is 0 only if everything passes.
/// </summary>
public sealed class DoctorRunner(
    IGpuProbe probe,
    IConnectorApi api,
    ISecretStore secrets,
    IConfigStore configStore,
    string version,
    Func<string, Task<long>> freeSpaceBytes,
    Func<string, string, Task<bool>> bundlePresent,
    ISelfTest? selfTest)
{
    private const int DefaultMinimumDriverMajor = 550;

    public async Task<IReadOnlyList<DoctorCheck>> RunAllAsync(CancellationToken cancellationToken)
    {
        var checks = new List<DoctorCheck>();
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);

        var gpus = await probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var driverOk = gpus.Count > 0 && gpus.All(g => DriverIsNewEnough(g.Driver));
        checks.Add(new DoctorCheck(
            "the NVIDIA driver",
            driverOk,
            gpus.Count == 0
                ? "install the NVIDIA driver for the machine's GPU"
                : "update the NVIDIA driver to a version the bundles need"));

        var scratchFree = await freeSpaceBytes(config.ScratchDir).ConfigureAwait(false);
        var scratchOk = scratchFree > 0;
        checks.Add(new DoctorCheck(
            "disk space for the scratch folder",
            scratchOk,
            "free up disk space or point scratchDir at a larger disk"));

        var bundlesFree = await freeSpaceBytes(config.ScratchDir).ConfigureAwait(false);
        checks.Add(new DoctorCheck(
            "disk space for the bundles",
            bundlesFree > 0,
            "free up disk space or point scratchDir at a larger disk"));

        HeartbeatResponse? answer = null;
        var credential = await secrets.LoadCredentialAsync(cancellationToken).ConfigureAwait(false);
        if (credential is null || credential.Value.IsEmpty)
        {
            checks.Add(new DoctorCheck("the API", false, "pair the machine with a code from the web app"));
            checks.Add(new DoctorCheck("the credential", false, "pair the machine with a code from the web app"));
            checks.Add(new DoctorCheck("the connector version", false, "pair the machine first"));
            checks.Add(new DoctorCheck("the bundles", false, "pair the machine first"));
            return checks;
        }

        try
        {
            answer = await api.HeartbeatAsync(
                new HeartbeatRequest(
                    version, "idle", [], null,
                    new Capabilities([], "win-x64", 0, config.Concurrency, [])),
                cancellationToken).ConfigureAwait(false);
            checks.Add(new DoctorCheck("the API", true, null));
        }
        catch (Exception)
        {
            checks.Add(new DoctorCheck("the API", false, "check the network and proxy settings, then try again"));
            checks.Add(new DoctorCheck("the credential", false, "pair the machine again"));
            checks.Add(new DoctorCheck("the connector version", false, "the API could not be reached"));
            checks.Add(new DoctorCheck("the bundles", false, "the API could not be reached"));
            return checks;
        }

        checks.Add(new DoctorCheck("the credential", !answer.Revoked, "the credential was revoked; pair the machine again"));

        var versionOk = !string.Equals(answer.Message, "update_required", StringComparison.Ordinal);
        checks.Add(new DoctorCheck(
            "the connector version",
            versionOk,
            $"update the connector to at least {answer.MinConnectorVersion}"));

        var bundlesOk = true;
        foreach (var (role, bundleVersion) in answer.Bundles)
        {
            if (!await bundlePresent(role, bundleVersion).ConfigureAwait(false))
            {
                bundlesOk = false;
                break;
            }
        }

        checks.Add(new DoctorCheck(
            "the bundles",
            bundlesOk,
            "download the missing bundles; they are fetched when the next run is claimed"));

        if (selfTest is not null && gpus.Count > 0 && bundlesOk)
        {
            var role = answer.Bundles.Keys.FirstOrDefault();
            if (role is not null)
            {
                var passed = await selfTest.RunAsync(role, cancellationToken).ConfigureAwait(false);
                checks.Add(new DoctorCheck("the CUDA self-test", passed, "run the checks again after updating the driver"));
            }
        }

        return checks;
    }

    /// <summary>The exit code of <c>doctor</c>: 0 only if every check passed.</summary>
    public static int ExitCode(IReadOnlyList<DoctorCheck> checks) => checks.All(c => c.Passed) ? 0 : 1;

    private static bool DriverIsNewEnough(string driver)
    {
        // A driver like "581.15": the major number is what the bundles' minimum is stated in.
        var major = driver.Split('.').FirstOrDefault();
        return int.TryParse(major, out var number) && number >= DefaultMinimumDriverMajor;
    }
}
