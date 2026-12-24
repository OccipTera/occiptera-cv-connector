namespace OccipLab.Connector.Config;

/// <summary>The address of the web app the tray's "Open OccipLab" opens: an absolute https address, or nothing.</summary>
public static class WebAddress
{
    public static string? OrNull(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0
            ? uri.AbsoluteUri
            : null;
}
