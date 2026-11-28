using System.Text.Json;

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
