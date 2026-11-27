namespace FoundryConnector.Cli;

/// <summary>
/// Which API address a start or a pairing may use (Q35). Outside <c>--dev</c> the connector only ever talks to an HTTPS address
/// that is not on the loopback: a non-https URL, a user-supplied key file and a loopback address are refused at start. With
/// <c>--dev</c> (announced on every start) <c>http://localhost</c> is allowed, so a machine can be tested against the local stack.
/// </summary>
public static class ApiUrlPolicy
{
    /// <summary>The address to pair with: the given one, or the default; a placeholder default is refused unless one was given.</summary>
    public static string ResolvePairUrl(string? given, bool dev)
    {
        var url = string.IsNullOrWhiteSpace(given) ? Defaults.ApiBaseUrl : given!.Trim();
        if (!dev && Defaults.ApiBaseUrlIsPlaceholder && string.IsNullOrWhiteSpace(given))
        {
            throw new UsageException(
                "the default API address is not set yet; give the address with --api https://…");
        }

        Enforce(url, dev);
        return url;
    }

    /// <summary>Refuses an address the connector will not start against; returns the address when it is fine.</summary>
    public static string Enforce(string url, bool dev)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsAbsoluteUri)
        {
            throw new UsageException($"the API address '{url}' is not a valid address");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            throw new UsageException($"the API address must be https (or http with --dev); '{url}' is neither");
        }

        if (!dev && uri.Scheme == Uri.UriSchemeHttp)
        {
            throw new UsageException("the API address must be https; http is only allowed with --dev");
        }

        if (!dev && IsLoopback(uri))
        {
            throw new UsageException("the API address must not be on this computer; use --dev to talk to a local stack");
        }

        return url;
    }

    private static bool IsLoopback(Uri uri) =>
        uri.Host is "localhost" or "127.0.0.1" or "::1" || uri.Host.Equals("0.0.0.0", StringComparison.Ordinal);
}
