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

    /// <summary>What the person sees when a pairing names an address other than the one built into this copy.</summary>
    public const string PairTargetMessage =
        "This copy of OccipLab Connector pairs only with its own API address. Install the current version from the web app's Add a machine dialog, or use --dev to pair with a test stack.";

    /// <summary>
    /// The address to pair with: the one built into this copy. A given address is only accepted when it is that one (outside <c>--dev</c>);
    /// a placeholder default is refused with <see cref="NoAddressMessage"/> when none was given. <paramref name="baked"/> is a test seam.
    /// </summary>
    public static string ResolvePairUrl(string? given, bool dev, string? baked = null)
    {
        baked ??= Defaults.ApiBaseUrl;
        var url = string.IsNullOrWhiteSpace(given) ? baked : given!.Trim();
        if (string.IsNullOrWhiteSpace(given) && MustNotBeUsed(url, dev))
        {
            throw new UsageException(NoAddressMessage + (dev ? " Give the address with --api https://…" : string.Empty));
        }

        return EnforcePairTarget(url, dev, baked);
    }

    /// <summary>
    /// <see cref="Enforce"/>, and outside <c>--dev</c> the address must also be the one built into this copy (scheme, host and port;
    /// case and a trailing slash are ignored). With <c>--dev</c> it is exactly <see cref="Enforce"/>.
    /// </summary>
    public static string EnforcePairTarget(string url, bool dev, string? baked = null)
    {
        Enforce(url, dev);
        if (dev)
        {
            return url;
        }

        if (!SameServer(url, baked ?? Defaults.ApiBaseUrl))
        {
            throw new UsageException(PairTargetMessage);
        }

        return url;
    }

    private static bool SameServer(string url, string baked) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var a)
        && Uri.TryCreate(baked.Trim(), UriKind.Absolute, out var b)
        && string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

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
