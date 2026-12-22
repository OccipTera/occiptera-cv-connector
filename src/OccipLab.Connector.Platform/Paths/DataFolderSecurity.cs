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

    /// <summary>Creates the folders and sets their access lists. <paramref name="serviceAccount"/> is the identity the service runs as. A root or child that
    /// already exists is trusted only when it is not a reparse point, holds none, and is owned by SYSTEM, Administrators or the service; otherwise this throws
    /// <see cref="DataFolderRefusedException"/> and nothing is registered.</summary>
    public static void Apply(IPaths paths, SecurityIdentifier serviceAccount) =>
        Apply(paths, serviceAccount, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), []);

    /// <summary>True when the folder exists, is not a reparse point, holds none, and is owned by SYSTEM, Administrators or <paramref name="serviceSid"/>.
    /// The entry itself is inspected, never what a link points to. Another caller (the old data folder) reuses this check.</summary>
    public static bool IsTrustedOwner(string path, SecurityIdentifier serviceSid) => IsTrustedOwner(path, serviceSid, []);

    internal static bool IsTrustedOwner(string path, SecurityIdentifier serviceSid, IReadOnlyCollection<SecurityIdentifier> extraTrusted)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(serviceSid);
        return Inspect(path, TrustedOwners(serviceSid, extraTrusted)) is null;
    }

    // Tests run without administrator rights, so they name the owner they can set; the public Apply always uses Administrators.
    internal static void Apply(IPaths paths, SecurityIdentifier serviceAccount, SecurityIdentifier owner, IReadOnlyCollection<SecurityIdentifier> extraTrusted)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(serviceAccount);

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var trusted = TrustedOwners(serviceAccount, extraTrusted);

        DirectorySecurity Build(bool usersRead)
        {
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var security = new DirectorySecurity();
            security.SetOwner(owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false); // nothing from ProgramData
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(serviceAccount, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
            if (usersRead)
            {
                // The log folder: sanitized text that every user of the machine may read, but not write.
                security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            }

            return security;
        }

        EnsureFolder(paths.Data, Build(false), trusted);
        foreach (var folder in new[] { paths.Config, paths.Runs, paths.Layers })
        {
            EnsureFolder(folder, Build(false), trusted);
        }

        EnsureFolder(paths.Logs, Build(true), trusted);
    }

    private static HashSet<SecurityIdentifier> TrustedOwners(SecurityIdentifier serviceSid, IReadOnlyCollection<SecurityIdentifier> extra)
    {
        var set = new HashSet<SecurityIdentifier>(extra)
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            serviceSid,
        };
        return set;
    }

    // A new folder is created with its owner and access list in the one create call, so there is no moment when it is open to others. An existing one is
    // used only after it passes the same inspection; a created one is inspected too, which catches a folder planted between the check and the create.
    private static void EnsureFolder(string path, DirectorySecurity security, HashSet<SecurityIdentifier> trusted)
    {
        var existed = Directory.Exists(path) || File.Exists(path);
        if (!existed)
        {
            new DirectoryInfo(path).Create(security);
        }

        var reason = Inspect(path, trusted);
        if (reason is not null)
        {
            throw new DataFolderRefusedException(path, reason);
        }

        if (existed)
        {
            // Trusted, but it may carry entries from before (for example Users): put back exactly the protected list. The owner is already acceptable.
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            {
                access.AddAccessRule(rule);
            }

            new DirectoryInfo(path).SetAccessControl(access);
        }
    }

    /// <summary>Null when the folder may be used, otherwise the reason it may not (no secrets in it).</summary>
    private static string? Inspect(string path, HashSet<SecurityIdentifier> trusted)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "it cannot be inspected";
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return "it is a link (reparse point)";
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            return "it is a file, not a folder";
        }

        try
        {
            var owner = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || !trusted.Contains(owner))
            {
                return "it is owned by an account that is not SYSTEM, Administrators or the connector service";
            }

            return ContainsReparsePoint(path) ? "it contains a link (reparse point)" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "it cannot be inspected";
        }
    }

    // Walks the tree without following any link: a reparse point is reported, never entered.
    private static bool ContainsReparsePoint(string folder)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false, IgnoreInaccessible = false };
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            if (entry is DirectoryInfo directory && ContainsReparsePoint(directory.FullName))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>An existing data folder is not safe to use. The message names the path and the reason, and nothing secret.</summary>
public sealed class DataFolderRefusedException(string path, string reason)
    : IOException($"The folder {path} cannot be used: {reason}. Remove it as an administrator, or ask who created it, then run install again.")
{
    public string Path { get; } = path;

    public string Reason { get; } = reason;
}
