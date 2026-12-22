using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Paths;

/// <summary>
/// The access an external training runner gets on Windows (#311). The runner starts in an AppContainer with one custom capability,
/// <see cref="CapabilityName"/>, and no network capability; the capability's SID is derived from the name, so it is the same on every machine and
/// the connector can put it in an access list before any runner exists. The name is shared with the training worker (its
/// <c>CAPABILITY_NAME</c>): a change is one pull request in each repository.
/// What is granted: read and execute on the unpacked runtime layers, read on <c>weights</c> under a model folder. Nothing else: not the code layer,
/// the config, the runs, the caches, the logs or the data root, where the credential lives. The entries change no file's content, so the layers'
/// SHA-256 verification is untouched.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class RunnerCapability : IRunnerAccess
{
    /// <summary>The capability's name, spelled exactly as the training worker spells it.</summary>
    public const string CapabilityName = "cvfoundryTrainingRunner";

    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    /// <summary>Read and execute (the same mask the worker uses for the operating system's own libraries).</summary>
    private const FileSystemRights LayerRights = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;

    /// <summary>Read only (no execute).</summary>
    private const FileSystemRights WeightsRights = FileSystemRights.Read | FileSystemRights.Synchronize;

    private readonly SecurityIdentifier _sid;

    public RunnerCapability()
        : this(DeriveSid())
    {
    }

    /// <summary>For tests, which use another SID so they never touch the real capability.</summary>
    internal RunnerCapability(SecurityIdentifier sid)
    {
        _sid = sid;
    }

    /// <summary>The capability SID Windows derives from <see cref="CapabilityName"/> (the first capability SID it returns, as the worker uses).</summary>
    public static SecurityIdentifier DeriveSid()
    {
        if (!DeriveCapabilitySidsFromName(CapabilityName, out var groups, out var groupCount, out var sids, out var sidCount) || sidCount < 1)
        {
            throw new InvalidOperationException("The runner capability could not be derived.");
        }

        try
        {
            return new SecurityIdentifier(Marshal.ReadIntPtr(sids));
        }
        finally
        {
            FreeArray(groups, groupCount);
            FreeArray(sids, sidCount);
        }
    }

    public bool GrantLayer(string folder) => Grant(folder, LayerRights, create: false);

    public bool GrantWeights(string weightsFolder) => Grant(weightsFolder, WeightsRights, create: true);

    private bool Grant(string folder, FileSystemRights rights, bool create)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        try
        {
            if (create)
            {
                Directory.CreateDirectory(folder);
            }

            var info = new DirectoryInfo(folder);
            var security = info.GetAccessControl(AccessControlSections.Access);
            var present = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Any(r => r.IdentityReference.Equals(_sid)
                    && r.AccessControlType == AccessControlType.Allow
                    && r.FileSystemRights == rights
                    && r.InheritanceFlags == Inherit
                    && r.PropagationFlags == PropagationFlags.None);
            if (present)
            {
                return true; // once only: no second entry
            }

            security.AddAccessRule(new FileSystemAccessRule(_sid, rights, Inherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static void FreeArray(IntPtr array, uint count)
    {
        if (array == IntPtr.Zero)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var item = Marshal.ReadIntPtr(array, i * IntPtr.Size);
            if (item != IntPtr.Zero)
            {
                LocalFree(item);
            }
        }

        LocalFree(array);
    }

    [LibraryImport("kernelbase.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeriveCapabilitySidsFromName(
        string capabilityName, out IntPtr groupSids, out uint groupSidCount, out IntPtr capabilitySids, out uint capabilitySidCount);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr memory);
}
