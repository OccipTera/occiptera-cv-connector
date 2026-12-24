using System.ComponentModel;
using System.Diagnostics;

namespace OccipLab.Connector.Tray;

/// <summary>A program the window starts with the administrator verb: a full path and arguments that are fixed text, never anything the user typed.</summary>
public sealed record ElevatedStart(string FileName, string Arguments);

/// <summary>How an elevated start ended.</summary>
public enum ElevatedOutcome
{
    /// <summary>The program ran and ended well.</summary>
    Done,

    /// <summary>The person closed or refused the administrator prompt: nothing was started and nothing changed.</summary>
    Cancelled,

    /// <summary>The program is not where it is expected to be.</summary>
    ProgramMissing,

    /// <summary>The program ran and reported a failure, or could not be started.</summary>
    Failed,
}

public sealed record ElevatedResult(ElevatedOutcome Outcome, int ExitCode = 0);

/// <summary>
/// What the tray may hand to the shell. Anything that comes from outside the tray (the service's answer, a configured address) is checked
/// first: a web address must be https, and the log folder must be a local folder that exists, never a network path or a program.
/// </summary>
public static class SafeLaunch
{
    /// <summary>The name of the Windows service the installer registers.</summary>
    public const string ServiceName = "OccipLabConnector";

    /// <summary>The Windows error for "the operation was cancelled by the user" (the administrator prompt was refused).</summary>
    private const int CancelledByUser = 1223;

    /// <summary>The service control manager's "the service is already running": for "Start it" that is as good as started.</summary>
    private const int ServiceAlreadyRunning = 1056;

    public static bool IsHttpsAddress(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0;

    public static bool IsLocalFolder(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal) && Directory.Exists(path);

    /// <summary>
    /// Detach: <c>occiplab-connector.exe unpair</c> from the program's own folder (<paramref name="baseDirectory"/> is <c>AppContext.BaseDirectory</c>), never found
    /// through the search path. The service's pipe lets only an elevated administrator unpair, which is what the administrator verb gives.
    /// </summary>
    public static ElevatedStart DetachStart(string baseDirectory) =>
        new(Path.Combine(baseDirectory, "occiplab-connector.exe"), "unpair");

    /// <summary>"Start it": <c>sc.exe start OccipLabConnector</c> from the system folder (<paramref name="systemDirectory"/> is <c>Environment.SystemDirectory</c>).</summary>
    public static ElevatedStart StartServiceStart(string systemDirectory) =>
        new(Path.Combine(systemDirectory, "sc.exe"), $"start {ServiceName}");

    /// <summary>
    /// Runs one of the two fixed starts with the administrator verb and waits for it. A refused prompt is <see cref="ElevatedOutcome.Cancelled"/> and changes nothing.
    /// The process start and the file check are injectable so every outcome is tested without a prompt.
    /// </summary>
    public static async Task<ElevatedResult> RunElevatedAsync(
        ElevatedStart start,
        Func<ProcessStartInfo, CancellationToken, Task<int>>? run = null,
        Func<string, bool>? exists = null,
        CancellationToken cancellationToken = default)
    {
        if (!(exists ?? File.Exists)(start.FileName))
        {
            return new ElevatedResult(ElevatedOutcome.ProgramMissing);
        }

        var info = new ProcessStartInfo(start.FileName, start.Arguments)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            var exitCode = await (run ?? StartAndWaitAsync)(info, cancellationToken).ConfigureAwait(false);
            return exitCode is 0 or ServiceAlreadyRunning
                ? new ElevatedResult(ElevatedOutcome.Done, exitCode)
                : new ElevatedResult(ElevatedOutcome.Failed, exitCode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == CancelledByUser)
        {
            return new ElevatedResult(ElevatedOutcome.Cancelled);
        }
        catch (Win32Exception)
        {
            return new ElevatedResult(ElevatedOutcome.Failed, -1);
        }
    }

    private static async Task<int> StartAndWaitAsync(ProcessStartInfo info, CancellationToken cancellationToken)
    {
        using var process = Process.Start(info) ?? throw new Win32Exception("The program did not start.");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    public static void OpenAddress(string? address)
    {
        if (IsHttpsAddress(address))
        {
            Process.Start(new ProcessStartInfo(address!) { UseShellExecute = true });
        }
    }

    public static void OpenFolder(string? folder)
    {
        if (IsLocalFolder(folder))
        {
            Process.Start(new ProcessStartInfo(folder!) { UseShellExecute = true });
        }
    }
}
