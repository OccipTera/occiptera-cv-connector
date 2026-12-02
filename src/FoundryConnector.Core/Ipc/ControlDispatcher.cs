using System.Text.Json;
using System.Text.RegularExpressions;

namespace FoundryConnector.Ipc;

/// <summary>
/// Turns one request line into one answer line (04 section 2a). The transport (a named pipe on Windows) tells it who the caller is; it never believes the
/// caller about that. A request is checked in this order: size, shape, whether the caller may do the operation, then the arguments, and only then does the
/// service act. A failure inside the service is answered with a plain sentence, never with exception text.
/// </summary>
public sealed class ControlDispatcher(IConnectorControl control)
{
    private const int MaxCodeLength = 32;
    private const int MaxNameLength = 60;
    private const int MaxApiUrlLength = 512;

    private static readonly TimeSpan PatternLimit = TimeSpan.FromMilliseconds(50);
    private static readonly Regex AttemptIdShape = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant, PatternLimit);
    private static readonly Regex GpuUuidShape = new("^GPU-[0-9a-fA-F-]{36}$", RegexOptions.CultureInvariant, PatternLimit);
    private static readonly Regex RoleShape = new("^[a-z0-9-]{1,32}$", RegexOptions.CultureInvariant, PatternLimit);

    public async Task<string> HandleAsync(string requestLine, CallerKind caller, CancellationToken cancellationToken)
    {
        PipeRequest? request;
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(requestLine) > PipeJson.MaxLineBytes)
            {
                return Refuse("The request is too large.");
            }

            request = JsonSerializer.Deserialize<PipeRequest>(requestLine, PipeJson.Options);
        }
        catch (JsonException)
        {
            return Refuse("The request is not understood.");
        }

        if (request is null || string.IsNullOrEmpty(request.Op))
        {
            return Refuse("The request is not understood.");
        }

        // Whether a machine is paired decides who may pair it; the state is read from the service, not from the caller.
        var paired = (request.Op is Operations.Pair or Operations.Unpair)
            && (await control.GetStatusAsync(cancellationToken).ConfigureAwait(false)).Paired;
        if (!PipePolicy.IsAllowed(request.Op, caller, paired))
        {
            return Refuse(caller == CallerKind.Other
                ? "This account cannot control the connector."
                : "That needs an administrator on this computer.");
        }

        try
        {
            return await RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ControlRefusedException ex)
        {
            return Refuse(ex.Message);
        }
        catch (ArgumentException)
        {
            return Refuse("The request is not understood.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Refuse("The connector could not do that. See its log.");
        }
    }

    private async Task<string> RunAsync(PipeRequest request, CancellationToken ct)
    {
        switch (request.Op)
        {
            case Operations.Status:
                return Ok(await control.GetStatusAsync(ct).ConfigureAwait(false));
            case Operations.Pause:
                await control.PauseAsync(ReadUntil(request.Args), ct).ConfigureAwait(false);
                return Ok(null);
            case Operations.Resume:
                await control.ResumeAsync(ct).ConfigureAwait(false);
                return Ok(null);
            case Operations.StopCurrentRun:
                return Ok(new { stopped = await control.StopCurrentRunAsync(ct).ConfigureAwait(false) });
            case Operations.StopRun:
            {
                // Shape first, then the service checks the run against what it holds; nothing is stopped before both pass.
                var attemptId = ReadPattern(request.Args, "attemptId", AttemptIdShape);
                var force = ReadOptionalBool(request.Args, "force") ?? false;
                return Ok(new { stopped = await control.StopRunAsync(attemptId, force, ct).ConfigureAwait(false) });
            }

            case Operations.SetGpuEnabled:
            {
                var uuid = ReadPattern(request.Args, "uuid", GpuUuidShape);
                var enabled = ReadOptionalBool(request.Args, "enabled") ?? throw new ArgumentException("enabled is missing");
                await control.SetGpuEnabledAsync(uuid, enabled, ct).ConfigureAwait(false);
                return Ok(null);
            }

            case Operations.RuntimeDownload:
                await control.RuntimeDownloadAsync(ReadPattern(request.Args, "role", RoleShape), ct).ConfigureAwait(false);
                return Ok(null);
            case Operations.RuntimePause:
                await control.RuntimePauseAsync(ReadPattern(request.Args, "role", RoleShape), ct).ConfigureAwait(false);
                return Ok(null);
            case Operations.RuntimeResume:
                await control.RuntimeResumeAsync(ReadPattern(request.Args, "role", RoleShape), ct).ConfigureAwait(false);
                return Ok(null);
            case Operations.RuntimeStop:
                await control.RuntimeStopAsync(ReadPattern(request.Args, "role", RoleShape), ct).ConfigureAwait(false);
                return Ok(null);
            case Operations.Pair:
            {
                var (code, name) = (ReadText(request.Args, "code", MaxCodeLength), ReadText(request.Args, "name", MaxNameLength));
                var api = ReadOptionalText(request.Args, "api", MaxApiUrlLength);
                return Ok(await control.PairAsync(code, name, api, ct).ConfigureAwait(false));
            }

            case Operations.Unpair:
                await control.UnpairAsync(ct).ConfigureAwait(false);
                return Ok(null);
            case Operations.RunChecks:
                return Ok(await control.RunChecksAsync(ct).ConfigureAwait(false));
            case Operations.OpenLogs:
                return Ok(new { folder = await control.GetLogsFolderAsync(ct).ConfigureAwait(false) });
            case Operations.Shutdown:
                await control.ShutdownAsync(ct).ConfigureAwait(false);
                return Ok(null);
            default:
                return Refuse("The request is not understood.");
        }
    }

    private static string ReadText(JsonElement? args, string name, int maxLength)
    {
        if (args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? string.Empty;
            if (text.Length is > 0 && text.Length <= maxLength && !text.Any(char.IsControl))
            {
                return text;
            }
        }

        throw new ArgumentException($"{name} is missing or not valid");
    }

    private static string ReadPattern(JsonElement? args, string name, Regex shape)
    {
        if (args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? string.Empty;
            try
            {
                if (shape.IsMatch(text))
                {
                    return text;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A pattern that cannot be matched in time is a request that is not valid.
            }
        }

        throw new ArgumentException($"{name} is missing or not valid");
    }

    /// <summary>A true or false argument that may be absent (null or missing); present, it must be a JSON boolean, never a word or a number.</summary>
    private static bool? ReadOptionalBool(JsonElement? args, string name)
    {
        if (args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }

            throw new ArgumentException($"{name} is not true or false");
        }

        return null;
    }

    /// <summary>A text argument that may be absent (null or missing); present, it must be valid, never silently ignored.</summary>
    private static string? ReadOptionalText(JsonElement? args, string name, int maxLength)
    {
        if (args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            return ReadText(args, name, maxLength);
        }

        return null;
    }

    private static DateTimeOffset? ReadUntil(JsonElement? args)
    {
        if (args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("until", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var until))
            {
                return until;
            }

            throw new ArgumentException("until is not a time");
        }

        return null;
    }

    private static string Ok(object? data) =>
        JsonSerializer.Serialize(new { ok = true, data }, PipeJson.Options);

    private static string Refuse(string message) =>
        JsonSerializer.Serialize(new { ok = false, error = message }, PipeJson.Options);
}
