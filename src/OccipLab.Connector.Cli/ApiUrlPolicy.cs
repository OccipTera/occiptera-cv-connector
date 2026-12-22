namespace OccipLab.Connector.Cli;

/// <summary>
/// Which API address a start or a pairing may use (Q35). Outside <c>--dev</c> the connector only ever talks to an HTTPS address
/// that is not on the loopback: a non-https URL, a user-supplied key file and a loopback address are refused at start. With
/// <c>--dev</c> (announced on every start) <c>http://localhost</c> is allowed, so a machine can be tested against the local stack.
/// </summary>
public static class ApiUrlPolicy
{
    /// <summary>What the person sees when this copy has no real API address (the window and the tray show it as is).</summary>
    public const string NoAddressMessage =
        "This copy of OccipLab Connector has no API address. Install the current version from the web app's Add a machine dialog.";

    /// <summary>True for an address that can never be reached: the placeholder the build keeps when it was given no address (a host under <c>.example</c>).</summary>
    public static bool IsPlaceholder(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.Host.EndsWith(".example", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("example", StringComparison.OrdinalIgnoreCase)
            : string.IsNullOrWhiteSpace(url);

    /// <summary>True when <paramref name="url"/> is the placeholder and the service is not in <c>--dev</c>: no network call may be made with it.</summary>
    public static bool MustNotBeUsed(string? url, bool dev) => !dev && IsPlaceholder(url);

    /// <summary>The address to pair with: the given one, or the default; a placeholder default is refused unless one was given.</summary>
    public static string ResolvePairUrl(string? given, bool dev)
    {
        var url = string.IsNullOrWhiteSpace(given) ? Defaults.ApiBaseUrl : given!.Trim();
        if (string.IsNullOrWhiteSpace(given) && MustNotBeUsed(url, dev))
        {
            throw new UsageException(NoAddressMessage + " Or give the address with --api https://…");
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
