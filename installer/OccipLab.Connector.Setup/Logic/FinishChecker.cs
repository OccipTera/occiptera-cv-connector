using System.Text.Json;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform.Ipc;
using OccipLab.Connector.Presentation.Setup;
using Microsoft.Win32;

namespace OccipLab.Connector.Setup;

/// <summary>The service's status over its local pipe, as the person who ran setup; null when it does not answer. Never throws for a service that is not there.</summary>
internal interface IStatusSource
{
    Task<StatusDto?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>Reads the machine's Run key (the tray at logon).</summary>
internal interface IRunValueReader
{
    /// <summary>The value's text, or null when there is none.</summary>
    string? Read(string valueName);
}

/// <summary>
/// The finished page's three read-only checks, run as the user: does the service answer (a few tries, because the service has only just been started), is the
/// tray registered to start with Windows, and the first GPU's name and driver. A check that fails or cannot be made is a row with a warning, never an error.
/// </summary>
internal sealed class FinishChecker(
    IStatusSource status,
    IRunValueReader runKey,
    int attempts = 8,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const string RunValueName = "OccipLabConnectorTray";

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public async Task<FinishChecks> RunAsync(CancellationToken cancellationToken)
    {
        StatusDto? answer = null;
        for (var attempt = 0; attempt < Math.Max(1, attempts); attempt++)
        {
            if (attempt > 0)
            {
                await _delay(Pause, cancellationToken).ConfigureAwait(false);
            }

            answer = await SafeStatusAsync(cancellationToken).ConfigureAwait(false);
            if (answer is not null)
            {
                break;
            }
        }

        var gpu = answer?.Gpus is { Count: > 0 } gpus ? gpus[0] : null;
        return new FinishChecks(answer is not null, SafeRunValue(), gpu?.Name, gpu?.Driver);
    }

    private async Task<StatusDto?> SafeStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await status.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private bool SafeRunValue()
    {
        try
        {
            return runKey.Read(RunValueName) is { Length: > 0 };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>The status call over the connector's pipe: the tray's own request and answer shapes, one line each way.</summary>
internal sealed class PipeStatusSource : IStatusSource
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly Func<string, CancellationToken, Task<string>> _send;

    public PipeStatusSource()
        : this((line, ct) => NamedPipeControlClient.CallAsync(NamedPipeControlServer.DefaultName, line, Timeout, ct))
    {
    }

    /// <summary>Another transport (one request line in, one answer line out): the tests.</summary>
    public PipeStatusSource(Func<string, CancellationToken, Task<string>> send)
    {
        _send = send;
    }

    public async Task<StatusDto?> GetAsync(CancellationToken cancellationToken)
    {
        string answerLine;
        try
        {
            var line = JsonSerializer.Serialize(new { op = Operations.Status, args = (object?)null }, PipeJson.Options);
            answerLine = await _send(line, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception
                                       or TimeoutException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // No pipe, or nobody answers in time: the service is not running (yet).
            return null;
        }

        try
        {
            var response = JsonSerializer.Deserialize<PipeResponse>(answerLine, PipeJson.Options);
            return response is { Ok: true, Data: { } data } ? data.Deserialize<StatusDto>(PipeJson.Options) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>HKLM <c>Software\Microsoft\Windows\CurrentVersion\Run</c> in the 64-bit view, where the MSI writes the tray's value.</summary>
internal sealed class RegistryRunKeyReader : IRunValueReader
{
    private const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public string? Read(string valueName)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hive.OpenSubKey(Key);
        return key?.GetValue(valueName) as string;
    }
}
