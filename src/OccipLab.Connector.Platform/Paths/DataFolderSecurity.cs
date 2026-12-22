using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Paths;

/// <summary>
/// Who may touch the connector's folders on Windows (04 section 5, 06 section 2). The data folder, with the credential, the downloaded layers, the run
/// folders and the caches, belongs to the service account, SYSTEM and Administrators: nothing is inherited from <c>%ProgramData%</c>, which would let every
/// user in. Only the log folder is also readable by Users, because it is sanitized and the tray's "Show logs" opens it.
/// </summary>
[SupportedOSPlatform("windows")]
public static class DataFolderSecurity
{
    /// <summary>The SID of the virtual account a Windows service runs under (<c>NT SERVICE\name</c>): derived from the service name, so it can be used
    /// in an access list before the service exists.</summary>
    public static SecurityIdentifier ServiceSid(string serviceName)
    {
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
#pragma warning disable CA5350 // Windows itself derives a service's SID with SHA-1; this must match it, it protects nothing.
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
#pragma warning restore CA5350
        var parts = Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4));
        return new SecurityIdentifier($"S-1-5-80-{string.Join('-', parts)}");
    }

    /// <summary>Creates the folders and sets their access lists. <paramref name="serviceAccount"/> is the identity the service runs as.</summary>
    public static void Apply(IPaths paths, SecurityIdentifier serviceAccount)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(serviceAccount);

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        Directory.CreateDirectory(paths.Data);
        var root = new DirectoryInfo(paths.Data);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false); // nothing from ProgramData
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(serviceAccount, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
        root.SetAccessControl(security);

        foreach (var folder in new[] { paths.Config, paths.Runs, paths.Layers, paths.Logs })
        {
            Directory.CreateDirectory(folder);
        }

        // The log folder: sanitized text that every user of the machine may read, but not write.
        var logs = new DirectoryInfo(paths.Logs);
        var logSecurity = logs.GetAccessControl();
        logSecurity.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        logs.SetAccessControl(logSecurity);
    }
}
