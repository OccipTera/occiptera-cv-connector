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

    /// <summary>True when the folder exists, is a real folder (not a link) and is itself owned by SYSTEM, Administrators or <paramref name="serviceSid"/>.
    /// Nothing inside it is looked at, so a link or a stray file deeper down does not change the answer. The old data folder's clean-up uses this to decide
    /// whether the tree may be touched at all.</summary>
    public static bool IsRootOwnerTrusted(string path, SecurityIdentifier serviceSid)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(serviceSid);
        var trusted = TrustedOwners(serviceSid, []);
        return Inspect(path, trusted, trusted, recursive: false) is null;
    }

    /// <summary>Null when the whole tree at <paramref name="path"/> may be deleted by a privileged caller, otherwise the reason it may not (no secrets in it).
    /// Walks without following any link and refuses when an entry is owned by an account that is not SYSTEM, Administrators or <paramref name="serviceSid"/>,
    /// or when any folder (the root included) lets such an account create, write, delete or change permissions: that account could swap a folder for a link
    /// between this walk and the delete. A link inside is not entered and is not an objection, because the delete removes it as a link.</summary>
    public static string? InspectTreeForRemoval(string path, SecurityIdentifier serviceSid)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(serviceSid);
        return InspectTreeForRemoval(path, TrustedOwners(serviceSid, []));
    }

    internal static string? InspectTreeForRemoval(string path, HashSet<SecurityIdentifier> trusted)
    {
        try
        {
            var root = new DirectoryInfo(path);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return "it is a link (reparse point)";
            }

            return InspectRemovable(root, trusted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return "it cannot be inspected";
        }
    }

    private const FileSystemRights WriteLikeRights = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private static string? InspectRemovable(DirectoryInfo folder, HashSet<SecurityIdentifier> trusted)
    {
        if (OwnerOf(folder) is not { } owner || !trusted.Contains(owner))
        {
            return "it contains a folder owned by an account that is not SYSTEM, Administrators or the connector service";
        }

        foreach (FileSystemAccessRule rule in folder.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                && (rule.FileSystemRights & WriteLikeRights) != 0
                && (rule.IdentityReference is not SecurityIdentifier sid || !trusted.Contains(sid)))
            {
                return "it contains a folder that an account other than SYSTEM, Administrators or the connector service may write to";
            }
        }

        var options = new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false, IgnoreInaccessible = false };
        foreach (var entry in folder.EnumerateFileSystemInfos("*", options))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue; // removed as a link, never entered
            }

            if (entry is DirectoryInfo directory)
            {
                if (InspectRemovable(directory, trusted) is { } reason)
                {
                    return reason;
                }
            }
            else if (OwnerOf(entry) is not { } fileOwner || !trusted.Contains(fileOwner))
            {
                return "it contains a file owned by an account that is not SYSTEM, Administrators or the connector service";
            }
        }

        return null;
    }

    internal static bool IsTrustedOwner(string path, SecurityIdentifier serviceSid, IReadOnlyCollection<SecurityIdentifier> extraTrusted)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(serviceSid);
        var trusted = TrustedOwners(serviceSid, extraTrusted);
        return Inspect(path, trusted, trusted, recursive: true) is null;
    }

    // Tests run without administrator rights, so they name the owner they can set; the public Apply always uses Administrators.
    internal static void Apply(IPaths paths, SecurityIdentifier serviceAccount, SecurityIdentifier owner, IReadOnlyCollection<SecurityIdentifier> extraTrusted,
        IReadOnlyCollection<SecurityIdentifier>? folderOnlyTrusted = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(serviceAccount);

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var trusted = TrustedOwners(serviceAccount, extraTrusted); // who may own anything inside the folders
        var folderTrusted = new HashSet<SecurityIdentifier>(trusted);  // who may own the folders themselves (tests add the account they run as)
        folderTrusted.UnionWith(folderOnlyTrusted ?? []);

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

        // The root is walked in full; a child inside it was covered by that walk, so it is only checked itself (not walked again).
        EnsureFolder(paths.Data, Build(false), folderTrusted, trusted, recursive: true);
        foreach (var folder in new[] { paths.Config, paths.Runs, paths.Layers })
        {
            EnsureFolder(folder, Build(false), folderTrusted, trusted, recursive: false);
        }

        EnsureFolder(paths.Logs, Build(true), folderTrusted, trusted, recursive: false);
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
    private static void EnsureFolder(string path, DirectorySecurity security, HashSet<SecurityIdentifier> folderTrusted, HashSet<SecurityIdentifier> entryTrusted, bool recursive)
    {
        var existed = Exists(path);
        if (!existed)
        {
            new DirectoryInfo(path).Create(security);
        }

        var reason = Inspect(path, folderTrusted, entryTrusted, recursive);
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

    // Asks about the entry itself, never what a link points to, so a dangling link counts as existing (and is then refused as a link).
    private static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // something is there that cannot be read: let the inspection refuse it
        }
    }

    /// <summary>Null when the folder may be used, otherwise the reason it may not (no secrets in it).</summary>
    private static string? Inspect(string path, HashSet<SecurityIdentifier> folderTrusted, HashSet<SecurityIdentifier> entryTrusted, bool recursive)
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
            if (OwnerOf(new DirectoryInfo(path)) is not { } rootOwner || !folderTrusted.Contains(rootOwner))
            {
                return "it is owned by an account that is not SYSTEM, Administrators or the connector service";
            }

            return recursive ? InspectEntries(new DirectoryInfo(path), entryTrusted) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return "it cannot be inspected";
        }
    }

    private static SecurityIdentifier? OwnerOf(FileSystemInfo entry) => entry switch
    {
        DirectoryInfo directory => directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier,
        FileInfo file => file.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier,
        _ => null,
    };

    // Walks the tree once without following any link: a reparse point is reported, never entered, and every file and folder must be owned by a trusted
    // account (a file a standard user planted in a trusted folder is as unsafe as a folder they own).
    private static string? InspectEntries(DirectoryInfo folder, HashSet<SecurityIdentifier> trusted)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false, IgnoreInaccessible = false };
        foreach (var entry in folder.EnumerateFileSystemInfos("*", options))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return "it contains a link (reparse point)";
            }

            var owner = OwnerOf(entry);
            if (owner is null || !trusted.Contains(owner))
            {
                return "it contains an entry owned by an account that is not SYSTEM, Administrators or the connector service";
            }

            if (entry is DirectoryInfo directory && InspectEntries(directory, trusted) is { } reason)
            {
                return reason;
            }
        }

        return null;
    }
}

/// <summary>An existing data folder is not safe to use. The message names the path and the reason, and nothing secret.</summary>
public sealed class DataFolderRefusedException(string path, string reason)
    : IOException($"The folder {path} cannot be used: {reason}. Remove it as an administrator, or ask who created it, then run install again.")
{
    public string Path { get; } = path;

    public string Reason { get; } = reason;
}
