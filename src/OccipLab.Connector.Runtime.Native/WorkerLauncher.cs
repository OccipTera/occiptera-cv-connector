using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Runtime.Native;

/// <summary>Where the layers of a verified bundle and the folders of one run are on this machine.</summary>
public sealed record LaunchPaths(
    string RunFolder, string CodeFolder, string BaseLayerFolder, string RoleLayerFolder, string CacheFolder, string ModelFolder);

/// <summary>What the machine adds for the worker on its own: the platform, the proxy the user configured, the Windows system folder.</summary>
public sealed record LaunchEnvironment(string Platform, string? Proxy, string? WindowsSystemRoot);

/// <summary>
/// Turns an assignment and its verified manifest into the one command the connector runs (04 section 4, design 10 section 6). Everything the worker can see
/// is decided here, from scratch: nothing is inherited from the service. The run token goes on the child's stdin as one JSON line and appears nowhere else.
/// </summary>
public static class WorkerLauncher
{
    // Defence in depth: writes to the role cache and models folders sit outside the run folder, so the volume's free space is watched too.
    public const long MinFreeDiskBytes = 5L * 1024 * 1024 * 1024;

    public static ProcessSpec Build(Assignment assignment, BundleManifest manifest, LaunchPaths paths, LaunchEnvironment machine)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(machine);

        var windows = string.Equals(machine.Platform, "win-x64", StringComparison.Ordinal);
        if (!windows && !string.Equals(machine.Platform, "linux-x64", StringComparison.Ordinal))
        {
            throw new BundleInvalidException("this platform has no runtime bundles");
        }

        // The assignment's environment was validated when it arrived; it is checked again here because this is where it becomes the worker's.
        foreach (var name in assignment.Env.Keys)
        {
            if (!AssignmentValidator.EnvAllowlist.Contains(name))
            {
                throw new BundleInvalidException("the assignment sets an environment name outside the allowlist");
            }
        }

        var separator = windows ? ';' : ':';
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in assignment.Env)
        {
            env[name] = value;
        }

        // The three generic folders (03 section 1, 04 section 4): the run folder is scratch, the cache and the models outlive the run.
        env["OCCIPLAB_RUN_DIR"] = paths.RunFolder;
        env["OCCIPLAB_CACHE_DIR"] = paths.CacheFolder;
        env["OCCIPLAB_MODEL_DIR"] = paths.ModelFolder;
        // The GPUs the server chose, by UUID; an empty value hides every GPU (a CPU-only workload).
        env["CUDA_VISIBLE_DEVICES"] = string.Join(',', assignment.GpuUuids);
        // Our compiled modules first, then the role's wheels; the base layer's own packages are on the interpreter's default path.
        env["PYTHONPATH"] = string.Join(separator, paths.CodeFolder, Path.Combine(paths.RoleLayerFolder, "site-packages"));
        env["PYTHONNOUSERSITE"] = "1";        // nothing from the user's own Python
        env["PYTHONDONTWRITEBYTECODE"] = "1"; // the layers are shared and never written to by a run
        env["PYTHONUTF8"] = "1";
        env["PYTHONUNBUFFERED"] = "1";
        env["TEMP"] = env["TMP"] = env["TMPDIR"] = Path.Combine(paths.RunFolder, "tmp");
        if (!string.IsNullOrWhiteSpace(machine.Proxy))
        {
            env["HTTPS_PROXY"] = machine.Proxy;
        }

        if (windows)
        {
            // Python and the CUDA libraries need the system folder to start on Windows; nothing else of the machine's environment is passed on.
            var root = string.IsNullOrWhiteSpace(machine.WindowsSystemRoot) ? @"C:\Windows" : machine.WindowsSystemRoot;
            env["SystemRoot"] = root;
            // Libraries read these by name and fail with a KeyError when they are missing (Ultralytics training died on WINDIR); both come from the system folder.
            env["WINDIR"] = root;
            env["COMSPEC"] = Path.Combine(root, "System32", "cmd.exe");
            env["PATH"] = Path.Combine(root, "System32");
        }
        else
        {
            env["HOME"] = paths.RunFolder;
            env["PATH"] = "/usr/bin:/bin";
        }

        var python = windows
            ? Path.Combine(paths.BaseLayerFolder, "python", "python.exe")
            : Path.Combine(paths.BaseLayerFolder, "python", "bin", "python3");
        var token = JsonSerializer.Serialize(new { runToken = assignment.RunToken.Reveal() }, Json.Options);

        return new ProcessSpec(
            python,
            // Started by import, not with -m: the code layer is compiled, and a compiled module has no code object for -m to run. The entry
            // module name was checked to be a plain dotted name when the manifest was verified, and it must define main().
            ["-u", "-c", $"import {manifest.EntryModule} as m; m.main()"],
            paths.RunFolder,
            env,
            new Secret(token),
            assignment.Limits.RamMb,
            TimeSpan.FromMinutes(assignment.Limits.MaxRuntimeMinutes),
            // The run folder is the scratch space: the sandbox ends the worker if it grows past the assignment's disk limit.
            paths.RunFolder,
            (long)assignment.ScratchGb * 1024 * 1024 * 1024,
            // The run folder always exists while the worker runs and sits on the data volume, unlike a role cache that may not be created yet.
            paths.RunFolder,
            MinFreeDiskBytes);
    }
}
