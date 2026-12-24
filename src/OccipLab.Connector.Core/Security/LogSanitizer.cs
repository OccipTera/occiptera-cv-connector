using System.Text.RegularExpressions;

namespace OccipLab.Connector.Security;

/// <summary>
/// Removes what must never reach the connector's log from text that came from outside it: a worker's output, an error message from the network.
/// A run token (a JWT), the connector credential, a bearer header and a signed link's signature are replaced; the rest of the text is kept.
/// This is a safety net, not the first line of defence: the connector never puts a <see cref="Secret"/> in a message to begin with.
/// </summary>
public static partial class LogSanitizer
{
    public const string Replacement = "<hidden>";

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"cvfc_[A-Za-z0-9_.-]{8,}")]
    private static partial Regex Credential();

    [GeneratedRegex(@"(?i)(bearer|connector)\s+[A-Za-z0-9._~+/=-]{8,}")]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"(?i)([?&](?:sig|signature|sv|se|sp|sr|skoid|sktid|sks|skv|st|spr)=)[^&\s""']*")]
    private static partial Regex SignedQuery();

    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = Jwt().Replace(text, Replacement);
        result = Credential().Replace(result, Replacement);
        result = AuthorizationHeader().Replace(result, "$1 " + Replacement);
        result = SignedQuery().Replace(result, "$1" + Replacement);
        return result;
    }

    /// <summary>The last <paramref name="maxBytes"/> bytes of the text (on a character boundary), redacted, for the <c>logTail</c> of a stopped run.</summary>
    public static string Tail(string text, int maxBytes = 4096)
    {
        ArgumentNullException.ThrowIfNull(text);
        var redacted = Redact(text);
        var bytes = System.Text.Encoding.UTF8.GetBytes(redacted);
        if (bytes.Length <= maxBytes)
        {
            return redacted;
        }

        var start = bytes.Length - maxBytes;
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80)
        {
            start++; // do not start in the middle of a character
        }

        return System.Text.Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }
}
