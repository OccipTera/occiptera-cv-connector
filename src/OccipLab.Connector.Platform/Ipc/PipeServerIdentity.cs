using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Service;

namespace OccipLab.Connector.Platform.Ipc;

/// <summary>The program answering on the connector's pipe is not the connector: nothing is sent to it.</summary>
public sealed class UntrustedPipeServerException(string message) : InvalidOperationException(message);

/// <summary>
/// Who may own the control pipe, as seen by a client (06 section 2). Pipe names are shared by every user of the machine, and the service starts
/// delayed, so another program could create the pipe first and wait for the tray to hand it a pairing code. The pipe object records who created it,
/// and that owner cannot be set to another account without administrator rights, so the client accepts only the connector's own identities.
/// </summary>
public static class PipeServerPolicy
{
    /// <summary>True when the pipe's owner is SYSTEM, the service's own virtual account, the account the client runs as (the foreground
    /// <c>run</c> case) or the Administrators group (an elevated administrator's default owner, who could do anything anyway).</summary>
    public static bool IsTrusted(
        SecurityIdentifier owner, SecurityIdentifier system, SecurityIdentifier serviceAccount, SecurityIdentifier currentUser, SecurityIdentifier administrators) =>
        owner == system || owner == serviceAccount || owner == currentUser || owner == administrators;
}

[SupportedOSPlatform("windows")]
public static class PipeServerIdentity
{
    /// <summary>Throws <see cref="UntrustedPipeServerException"/> unless the pipe a client connected to was created by a trusted identity.</summary>
    public static void Verify(NamedPipeClientStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        SecurityIdentifier? owner;
        try
        {
            owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or PrivilegeNotHeldException)
        {
            throw new UntrustedPipeServerException("the owner of the connector's pipe could not be read");
        }

        using var me = WindowsIdentity.GetCurrent();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var service = DataFolderSecurity.ServiceSid(ScCommands.ServiceName);
        if (owner is null || me.User is null || !PipeServerPolicy.IsTrusted(owner, system, service, me.User, administrators))
        {
            throw new UntrustedPipeServerException("the connector's pipe was not created by the connector service");
        }
    }
}
