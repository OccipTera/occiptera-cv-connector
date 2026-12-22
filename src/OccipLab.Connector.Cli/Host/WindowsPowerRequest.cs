using System.Runtime.InteropServices;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Cli.Host;

/// <summary>
/// Keeps the machine awake while a run is active (Q35, 04 section 3): Windows sleeps an idle desktop after its power plan's
/// timeout, which would stop the run and lose the lease. The hold is <c>SetThreadExecutionState(ES_CONTINUOUS |
/// ES_SYSTEM_REQUIRED)</c> on a dedicated thread, released when the hold is disposed; the battery state comes from
/// <c>GetSystemPowerStatus</c>. On other operating systems the hold is a no-op and the machine is never "on battery".
/// </summary>
public sealed partial class WindowsPowerRequest : IPowerRequest
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    /// <summary>The Windows SYSTEM_POWER_STATUS: four bytes then two 32-bit values, 12 bytes in all. The operating system writes all of it, so a
    /// smaller declaration corrupts memory (it did, with 16-bit values: the first real run crashed with an access violation).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U4)]
    private static partial uint SetThreadExecutionState(uint esFlags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    public IDisposable HoldSystemAwake(string reason)
    {
        if (!OperatingSystem.IsWindows())
        {
            return NullHold.Instance;
        }

        // The state is per thread: a dedicated thread holds it for the life of the run, and disposing the hold ends the thread.
        var release = new CancellationTokenSource();
        var thread = new Thread(() =>
        {
            SetThreadExecutionState(EsContinuous | EsSystemRequired);
            SpinWait.SpinUntil(() => release.IsCancellationRequested, -1);
        })
        {
            IsBackground = true,
            Name = "occiplab-connector power hold",
        };
        thread.Start();
        return new Hold(thread, release);
    }

    public bool OnBattery
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            return GetSystemPowerStatus(out var status) && status.ACLineStatus == 0;
        }
    }

    private sealed class Hold(Thread thread, CancellationTokenSource release) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            release.Cancel();
            thread.Join(TimeSpan.FromSeconds(5));
            release.Dispose();
        }
    }

    private sealed class NullHold : IDisposable
    {
        public static readonly NullHold Instance = new();

        public void Dispose()
        {
        }
    }
}
