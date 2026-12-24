namespace OccipLab.Connector.Http;

/// <summary>
/// The API address the connector talks to, which can change while it runs: an unpaired service starts without one, and pairing names it. The
/// client reads it for every request, so the loop that was started before pairing talks to the right place afterwards.
/// </summary>
public sealed class ApiAddress(Uri initial)
{
    private volatile Uri _current = initial;

    public Uri Current
    {
        get => _current;
        set => _current = value ?? throw new ArgumentNullException(nameof(value));
    }
}
