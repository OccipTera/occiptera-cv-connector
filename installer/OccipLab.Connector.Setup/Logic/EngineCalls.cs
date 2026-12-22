using System.Runtime.InteropServices;
using OccipLab.Connector.Presentation.Setup;

namespace OccipLab.Connector.Setup;

/// <summary>The engine's blocking phases, as the setup program calls them (the real one is an adapter over the Burn engine; the tests throw from a fake).</summary>
internal interface IEngineApi
{
    void Detect();

    void Plan(SetupOperation operation);

    void Apply(IntPtr windowHandle);
}

/// <summary>
/// Calls the engine's phases so that an exception can never leave setup waiting for an event that will not come: the exception is logged and turned into
/// the failure the phase would have reported (an HRESULT), and handed to the flow, so a quiet run ends with a code and a window shows the failed page.
/// </summary>
internal sealed class EngineCalls(IEngineApi api, Action<string> log, Action<int> detectFailed, Action<int> planFailed, Action<int> applyFailed, Func<IntPtr> fallbackParent)
{
    private const int GenericFailure = unchecked((int)0x80004005);
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Runs one phase now, on the calling thread. True when it ran without throwing (the engine's own events report its outcome).</summary>
    public bool Detect() => Guard("detect", api.Detect, detectFailed);

    public bool Plan(SetupOperation operation) => Guard("plan", () => api.Plan(operation), planFailed);

    /// <summary>
    /// Applies with a parent window the engine accepts: the setup window's handle when there is one, otherwise (a quiet run has no window) the fallback,
    /// which is the desktop window, because the engine refuses a zero handle with E_INVALIDARG. When neither gives a handle the engine is not called and
    /// the apply fails as the engine would have.
    /// </summary>
    public bool Apply(IntPtr windowHandle)
    {
        var parent = windowHandle;
        var which = "the setup window";
        if (parent == IntPtr.Zero)
        {
            which = "the desktop window as the fallback";
            try
            {
                parent = fallbackParent();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                parent = IntPtr.Zero;
                SafeLog($"The fallback parent window could not be found: {ex.Message}");
            }
        }

        if (parent == IntPtr.Zero)
        {
            SafeLog("Apply has no parent window (the setup window and the fallback both gave none); the engine is not called.");
            try
            {
                applyFailed(InvalidArgument);
            }
            catch (Exception inner) when (inner is not OutOfMemoryException)
            {
                // The route back to the flow failed (the window is gone): nothing more can be done from here.
            }

            return false;
        }

        SafeLog($"Apply parent window: 0x{parent.ToInt64():X} ({which})");
        return Guard("apply", () => api.Apply(parent), applyFailed);
    }

    /// <summary>The same phases on a worker thread: the engine blocks until its phase ends.</summary>
    public Task DetectAsync() => Task.Run(Detect);

    public Task PlanAsync(SetupOperation operation) => Task.Run(() => Plan(operation));

    public Task ApplyAsync(IntPtr windowHandle) => Task.Run(() => Apply(windowHandle));

    /// <summary>The HRESULT an exception stands for: a COM or Win32 failure carries its own; any other exception is E_FAIL (the log has its text).</summary>
    public static int HResultOf(Exception exception) =>
        exception is ExternalException { HResult: < 0 } external ? external.HResult : GenericFailure;

    private void SafeLog(string message)
    {
        try
        {
            log(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failing log must not stop the phase.
        }
    }

    private bool Guard(string phase, Action call, Action<int> failed)
    {
        try
        {
            call();
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var hresult = HResultOf(ex);
            try
            {
                log($"The engine's {phase} call threw 0x{unchecked((uint)hresult):X8}: {ex.Message}");
                failed(hresult);
            }
            catch (Exception inner) when (inner is not OutOfMemoryException)
            {
                // The route back to the flow failed too (the window is gone): nothing more can be done from here.
            }

            return false;
        }
    }
}
