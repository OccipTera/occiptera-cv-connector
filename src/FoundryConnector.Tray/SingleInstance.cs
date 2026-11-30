namespace FoundryConnector.Tray;

/// <summary>
/// One tray per signed-in user, and a way for a second start to reach the first. The first start holds the mutex and waits on a per-user event;
/// the second start sets that event and leaves, so "open the window" brings the existing window forward instead of adding a second icon.
/// Both objects are in the session's <c>Local\</c> namespace, so another user's tray is never touched.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string DefaultMutexName = @"Local\FoundryConnector.Tray";
    public const string DefaultShowEventName = @"Local\FoundryConnector.Tray.Show";

    private readonly string _mutexName;
    private readonly string _showEventName;
    private Mutex? _mutex;
    private EventWaitHandle? _show;
    private RegisteredWaitHandle? _registration;

    public SingleInstance(string mutexName = DefaultMutexName, string showEventName = DefaultShowEventName)
    {
        _mutexName = mutexName;
        _showEventName = showEventName;
    }

    /// <summary>True when this process is the first one; the mutex is then held until <see cref="Dispose"/>.</summary>
    public bool TryBecomeFirst()
    {
        // The event first: a second start that arrives a moment after the mutex is taken must find it there.
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, _showEventName);
        _mutex = new Mutex(true, _mutexName, out var createdNew);
        if (!createdNew)
        {
            _mutex.Dispose();
            _mutex = null;
        }

        return createdNew;
    }

    /// <summary>Tells the first instance to show its window. A signal sent before the first instance starts waiting is kept (the event stays set).</summary>
    public void SignalFirst() => _show?.Set();

    /// <summary>Calls <paramref name="onSignal"/> (on a pool thread) each time a later start signals; the host moves it to the UI thread.</summary>
    public void WaitForSignals(Action onSignal)
    {
        if (_show is null || _mutex is null)
        {
            return;
        }

        _registration = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => onSignal(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _show?.Dispose();
        if (_mutex is not null)
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }
}
