using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using FoundryConnector.Paths;
using FoundryConnector.Service;
using Microsoft.Win32.SafeHandles;

namespace FoundryConnector.Platform.Ipc;

/// <summary>The program answering on the connector's pipe is not the connector: nothing is sent to it.</summary>
public sealed class UntrustedPipeServerException(string message) : InvalidOperationException(message);

/// <summary>
/// Who may answer on the control pipe, as seen by a client (06 section 2). Pipe names are shared by every user of the machine, and the service starts
/// delayed, so another program could create the pipe first and wait for the tray to hand it a pairing code. The client therefore asks the operating
/// system which account runs the process on the other end and accepts only the connector's own identities.
/// </summary>
public static class PipeServerPolicy
{
    /// <summary>True when the server's account is SYSTEM, the service's own virtual account, or the account the client runs as (the foreground
    /// <c>run</c> case).</summary>
    public static bool IsTrusted(SecurityIdentifier server, SecurityIdentifier system, SecurityIdentifier serviceAccount, SecurityIdentifier currentUser) =>
        server == system || server == serviceAccount || server == currentUser;
}

[SupportedOSPlatform("windows")]
public static partial class PipeServerIdentity
{
    /// <summary>Throws <see cref="UntrustedPipeServerException"/> unless the process behind the connected pipe is a trusted identity.</summary>
    public static void Verify(NamedPipeClientStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId))
        {
            throw new UntrustedPipeServerException("the program on the connector's pipe could not be identified");
        }

        // The process list of the terminal services names the owner of every process to every user; a process token would not be readable for a
        // service account from a standard user's session.
        var account = OwnerOf(processId)
            ?? throw new UntrustedPipeServerException("the program on the connector's pipe could not be identified");

        using var me = WindowsIdentity.GetCurrent();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var service = DataFolderSecurity.ServiceSid(ScCommands.ServiceName);
        if (me.User is null || !PipeServerPolicy.IsTrusted(account, system, service, me.User))
        {
            throw new UntrustedPipeServerException("the program on the connector's pipe is not the connector service");
        }
    }

    private static SecurityIdentifier? OwnerOf(uint processId)
    {
        if (!WTSEnumerateProcessesW(IntPtr.Zero, 0, 1, out var list, out var count))
        {
            return null;
        }

        try
        {
            var size = Marshal.SizeOf<WtsProcessInfo>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WtsProcessInfo>(list + (i * size));
                if (info.ProcessId == processId)
                {
                    return info.UserSid == IntPtr.Zero ? null : new SecurityIdentifier(info.UserSid);
                }
            }

            return null;
        }
        finally
        {
            WTSFreeMemory(list);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsProcessInfo
    {
        public uint SessionId;
        public uint ProcessId;
        public IntPtr ProcessName;
        public IntPtr UserSid;
        public uint NumberOfThreads;
        public uint HandleCount;
        public uint PagefileUsage;
        public uint PeakPagefileUsage;
        public uint WorkingSetSize;
        public uint PeakWorkingSetSize;
        public long UserTime;
        public long KernelTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateProcessesW(IntPtr server, uint reserved, uint version, out IntPtr processInfo, out uint count);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(IntPtr memory);
}
