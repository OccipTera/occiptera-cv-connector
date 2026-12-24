using System.ComponentModel;
using System.Diagnostics;

namespace OccipLab.Connector.Setup;

/// <summary>A program setup starts: a full path and arguments that are fixed text (the only variable part is the install folder, which is validated).</summary>
internal sealed record ProcessSpec(string FileName, string Arguments, bool Elevate = false);

/// <summary>Starts programs for setup. The real one is the shell; the tests record what was asked.</summary>
internal interface IProcessStarter
{
    /// <summary>Starts the program and does not wait for it.</summary>
    void Start(ProcessSpec spec);

    /// <summary>Runs the program (with the administrator verb when asked) and waits; returns its exit code. A refused prompt throws <see cref="Win32Exception"/> 1223.</summary>
    Task<int> RunAsync(ProcessSpec spec, CancellationToken cancellationToken);
}

/// <summary>The only three things setup starts, each with a full path and fixed arguments (design 25, section 12.4).</summary>
internal static class SetupLaunches
{
    public const string TrayFileName = "OccipLab.Connector.Tray.exe";
    public const string PairArgument = "--pair";
    public const string ServiceName = "OccipLabConnector";

    /// <summary>The "service is already running" answer of the service control manager: as good as started.</summary>
    public const int ServiceAlreadyRunning = 1056;

    /// <summary>The installed tray, started as the person who ran setup; with <paramref name="pair"/> it opens the pairing dialog (the main window when already paired).</summary>
    public static ProcessSpec Tray(string installFolder, bool pair) =>
        new(Path.Combine(installFolder, TrayFileName), pair ? PairArgument : string.Empty);

    /// <summary><c>sc.exe start OccipLabConnector</c> from the system folder, with the administrator verb (as the window's "Start it").</summary>
    public static ProcessSpec StartService(string systemDirectory) =>
        new(Path.Combine(systemDirectory, "sc.exe"), $"start {ServiceName}", Elevate: true);

    /// <summary>The setup log, opened by Windows with whatever shows a text file; only a local, existing <c>.log</c> or <c>.txt</c> file.</summary>
    public static ProcessSpec? OpenLog(string? logPath, Func<string, bool> exists)
    {
        if (string.IsNullOrWhiteSpace(logPath) || !Path.IsPathFullyQualified(logPath) || logPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var extension = Path.GetExtension(logPath);
        if (!extension.Equals(".log", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return exists(logPath) ? new ProcessSpec(logPath, string.Empty) : null;
    }
}

/// <summary>The real starter: the shell, with the administrator verb for the one elevated program.</summary>
internal sealed class ShellProcessStarter : IProcessStarter
{
    public void Start(ProcessSpec spec)
    {
        using var process = Process.Start(Info(spec));
    }

    public async Task<int> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        using var process = Process.Start(Info(spec)) ?? throw new Win32Exception("The program did not start.");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static ProcessStartInfo Info(ProcessSpec spec)
    {
        var info = new ProcessStartInfo(spec.FileName, spec.Arguments) { UseShellExecute = true };
        var folder = Path.GetDirectoryName(spec.FileName);
        if (!string.IsNullOrEmpty(folder))
        {
            info.WorkingDirectory = folder;
        }

        if (spec.Elevate)
        {
            info.Verb = "runas";
            info.WindowStyle = ProcessWindowStyle.Hidden;
        }

        return info;
    }
}
