using System.Diagnostics;
using System.Security.Principal;

namespace OccipLab.Connector.Service;

/// <summary>Registers and removes the background service.</summary>
public interface IServiceInstaller
{
    Task InstallAsync(string executablePath, CancellationToken cancellationToken);

    Task UninstallAsync(CancellationToken cancellationToken);

    /// <summary>Starts the registered service; false when it did not start (it is then started at the next boot, or by hand).</summary>
    Task<bool> StartAsync(CancellationToken cancellationToken);
}

public sealed class ServiceInstallException(string message) : Exception(message);

/// <summary>The exact <c>sc.exe</c> commands, as argument lists, so what the installer does can be read and tested without touching the machine.</summary>
public static class ScCommands
{
    public const string ServiceName = "OccipLabConnector";

    /// <summary>The virtual service account: not LocalSystem, not an administrator (04 section 5).</summary>
    public const string Account = "NT SERVICE\\" + ServiceName;

    /// <summary>The commands that register the service, in order. The program is started as <c>run --service</c>.</summary>
    public static IReadOnlyList<string[]> Install(string executablePath)
    {
        if (!Path.IsPathFullyQualified(executablePath) || executablePath.Contains('"', StringComparison.Ordinal) || executablePath.Any(char.IsControl))
        {
            throw new ServiceInstallException("the program's path must be a full path without quotes");
        }

        return
        [
            // A virtual account needs no password; delayed automatic start keeps it out of the way of the boot.
            ["create", ServiceName, "binPath=", $"\"{executablePath}\" run --service", "start=", "delayed-auto", "obj=", Account, "DisplayName=", "OccipLab Connector"],
            ["description", ServiceName, "Runs OccipLab work on this computer's NVIDIA GPU. It only ever connects out to your account."],
            // Restart after a failure: quickly twice, then after five minutes; the count resets after a day.
            ["failure", ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000/restart/300000"],
            // The service gets its own SID, which is what the data folder's access list names.
            ["sidtype", ServiceName, "unrestricted"],
        ];
    }

    /// <summary>
    /// The environment the service process starts with. <c>sc.exe</c> cannot set one, so the installer writes it to the service's own
    /// <c>Environment</c> registry value. It turns the .NET diagnostics off: no diagnostic port, no debugger, no profiler (#80 review, #520).
    /// </summary>
    public static IReadOnlyList<string> ServiceEnvironment { get; } =
    [
        "DOTNET_EnableDiagnostics=0",
        "DOTNET_EnableDiagnostics_IPC=0",
        "DOTNET_EnableDiagnostics_Debugger=0",
        "DOTNET_EnableDiagnostics_Profiler=0",
    ];

    /// <summary>The registry key of the registered service, below <c>HKEY_LOCAL_MACHINE</c>.</summary>
    public const string ServiceRegistryKey = @"SYSTEM\CurrentControlSet\Services\" + ServiceName;

    public static string[] Start() => ["start", ServiceName];

    public static IReadOnlyList<string[]> Uninstall() => [["stop", ServiceName], ["delete", ServiceName]];
}

/// <summary>
/// Windows: registers the service with <c>sc.exe</c>. It needs an elevated administrator and says so in plain words when it does not have one. A failure part
/// way through removes what was already created, so a half-registered service is never left behind.
/// </summary>
public sealed class ScServiceInstaller(
    Func<string[], CancellationToken, Task<int>>? run = null,
    Func<bool>? isAdministrator = null,
    Action<IReadOnlyList<string>>? setEnvironment = null) : IServiceInstaller
{
    private readonly Action<IReadOnlyList<string>> _setEnvironment = setEnvironment ?? WriteServiceEnvironment;
    private readonly Func<string[], CancellationToken, Task<int>> _run = run ?? RunScAsync;
    private readonly Func<bool> _isAdministrator = isAdministrator ?? CurrentProcessIsAdministrator;

    public async Task InstallAsync(string executablePath, CancellationToken cancellationToken)
    {
        if (!_isAdministrator())
        {
            throw new ServiceInstallException("Installing the service needs administrator rights: run this command from an elevated terminal.");
        }

        var commands = ScCommands.Install(executablePath);
        for (var i = 0; i < commands.Count; i++)
        {
            var code = await _run(commands[i], cancellationToken).ConfigureAwait(false);
            if (code != 0)
            {
                if (i > 0)
                {
                    await RemoveQuietlyAsync().ConfigureAwait(false);
                }

                throw new ServiceInstallException($"The service could not be registered (sc {commands[i][0]} answered {code}).");
            }
        }

        // The service exists now: give it its environment, and take it away again if that fails.
        try
        {
            _setEnvironment(ScCommands.ServiceEnvironment);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
        {
            await RemoveQuietlyAsync().ConfigureAwait(false);
            throw new ServiceInstallException("The service could not be registered (its environment could not be written).");
        }
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        // 0 started it; 1056 means it was already running.
        var code = await _run(ScCommands.Start(), cancellationToken).ConfigureAwait(false);
        return code is 0 or 1056;
    }

    public async Task UninstallAsync(CancellationToken cancellationToken)
    {
        if (!_isAdministrator())
        {
            throw new ServiceInstallException("Removing the service needs administrator rights: run this command from an elevated terminal.");
        }

        // A service that is not there, or not running, is not an error: the goal is that it is gone.
        foreach (var command in ScCommands.Uninstall())
        {
            await _run(command, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RemoveQuietlyAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var command in ScCommands.Uninstall())
        {
            try
            {
                await _run(command, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                // Best effort: the original failure is what the user is told.
            }
        }
    }

    private static void WriteServiceEnvironment(IReadOnlyList<string> environment)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("The service environment is a Windows registry value.");
        }

        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ScCommands.ServiceRegistryKey, writable: true)
            ?? throw new IOException("The service's registry key is missing.");
        key.SetValue("Environment", environment.ToArray(), Microsoft.Win32.RegistryValueKind.MultiString);
    }

    private static bool CurrentProcessIsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static async Task<int> RunScAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("sc.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("sc.exe did not start");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }
}
