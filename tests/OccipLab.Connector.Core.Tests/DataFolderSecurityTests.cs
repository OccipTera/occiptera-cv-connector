using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using OccipLab.Connector.Cli;
using OccipLab.Connector.Cli.Commands;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Service;
using Xunit;

namespace OccipLab.Connector.Core.Tests;

/// <summary>The data root is created with its owner and protected list in one call, and an existing one is refused unless it is safe (#410). Windows only.</summary>
public sealed class DataFolderSecurityTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "fc-df-" + Guid.NewGuid().ToString("N"));

    public DataFolderSecurityTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private ConnectorPaths NewPaths(out string root)
    {
        root = Path.Combine(_temp, "ProgramData", "OccipLabConnector");
        return new ConnectorPaths(root, Path.Combine(root, "config"), Path.Combine(root, "logs"));
    }

    private static void Junction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsElevatedOrAdminOwned(string path)
    {
        var owner = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        return owner == new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) || owner == new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
    }

    [Fact]
    public void A_fresh_install_makes_the_root_with_the_named_owner_and_a_protected_list()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Fresh();
    }

    [SupportedOSPlatform("windows")]
    private void Fresh()
    {
        var paths = NewPaths(out _);
        using var me = WindowsIdentity.GetCurrent();
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        // Not run elevated here, so the owner is the current user; the public Apply passes Administrators.
        DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]);

        foreach (var folder in new[] { paths.Data, paths.Config, paths.Runs, paths.Layers, paths.Logs })
        {
            var security = new DirectoryInfo(folder).GetAccessControl();
            Assert.Equal(me.User, security.GetOwner(typeof(SecurityIdentifier)));
            Assert.True(security.AreAccessRulesProtected);
        }

        bool UsersEntry(string folder) => new DirectoryInfo(folder).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Any(r => r.IdentityReference == users);
        Assert.False(UsersEntry(paths.Data));
        Assert.False(UsersEntry(paths.Config));
        Assert.False(UsersEntry(paths.Runs));
        Assert.False(UsersEntry(paths.Layers));
        Assert.True(UsersEntry(paths.Logs));
    }

    [Fact]
    public void The_public_apply_names_administrators_as_the_owner()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Elevated();
    }

    [SupportedOSPlatform("windows")]
    private void Elevated()
    {
        using var me = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator))
        {
            // Without administrator rights Windows will not let anyone set Administrators as owner, so the call must fail with exactly this exception
            // (the owner it names is the one it tried to set) and leave no trusted-looking root behind.
            var paths = NewPaths(out _);
            Assert.Throws<IOException>(() => DataFolderSecurity.Apply(paths, me.User!));
            return;
        }

        var p = NewPaths(out _);
        DataFolderSecurity.Apply(p, me.User!);
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new DirectoryInfo(p.Data).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
    }

    [Fact]
    public void A_root_pre_created_by_a_standard_user_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        PreCreated();
    }

    [SupportedOSPlatform("windows")]
    private void PreCreated()
    {
        var paths = NewPaths(out var root);
        Directory.CreateDirectory(root);
        if (IsElevatedOrAdminOwned(root))
        {
            return; // an elevated test run creates folders owned by Administrators, which is trusted: nothing to prove here
        }

        using var me = WindowsIdentity.GetCurrent();
        var ex = Assert.Throws<DataFolderRefusedException>(() => DataFolderSecurity.Apply(paths, DataFolderSecurity.ServiceSid("OccipLabConnector")));
        Assert.Contains(root, ex.Message, StringComparison.Ordinal);
        Assert.Contains("owned by", ex.Message, StringComparison.Ordinal);
        Assert.False(DataFolderSecurity.IsTrustedOwner(root, DataFolderSecurity.ServiceSid("OccipLabConnector")));
        Assert.False(Directory.Exists(paths.Config));
    }

    [Fact]
    public void A_root_that_is_a_junction_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var paths = NewPaths(out var root);
        var target = Path.Combine(_temp, "elsewhere");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        Junction(root, target);

        Refused(paths, root, "link");
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public void A_root_that_is_a_dangling_junction_is_refused_not_a_raw_io_error()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var paths = NewPaths(out var root);
        var target = Path.Combine(_temp, "gone");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        Junction(root, target);
        Directory.Delete(target);

        Refused(paths, root, "link");
    }

    [Fact]
    public void A_file_inside_a_trusted_folder_owned_by_someone_else_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        UntrustedFile(deep: false);
    }

    [Fact]
    public void A_deep_file_and_a_subfolder_owned_by_someone_else_are_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        UntrustedFile(deep: true);
    }

    // The account the tests run as is trusted for the folders themselves only, so what it creates inside them stands for what a standard user planted.
    [SupportedOSPlatform("windows")]
    private void UntrustedFile(bool deep)
    {
        var paths = NewPaths(out _);
        using var me = WindowsIdentity.GetCurrent();
        DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]);
        var folder = deep ? Path.Combine(paths.Runs, "a", "b") : paths.Config;
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "planted.txt"), "x");

        var ex = Assert.Throws<DataFolderRefusedException>(() => DataFolderSecurity.Apply(paths, DataFolderSecurity.ServiceSid("OccipLabConnector"), me.User!, [], [me.User!]));
        Assert.Equal(paths.Data, ex.Path);
        Assert.Contains("owned by", ex.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_child_that_is_a_junction_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        ChildJunction();
    }

    [SupportedOSPlatform("windows")]
    private void ChildJunction()
    {
        var paths = NewPaths(out _);
        using var me = WindowsIdentity.GetCurrent();
        var target = Path.Combine(_temp, "elsewhere");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(paths.Data);
        Junction(paths.Layers, target);

        var ex = Assert.Throws<DataFolderRefusedException>(() => DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]));
        Assert.Equal(paths.Data, ex.Path); // the root is walked first and holds the link
        Assert.Contains("link", ex.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_link_deep_inside_a_child_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        DeepLink();
    }

    [SupportedOSPlatform("windows")]
    private void DeepLink()
    {
        var paths = NewPaths(out _);
        using var me = WindowsIdentity.GetCurrent();
        var target = Path.Combine(_temp, "elsewhere");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.Combine(paths.Runs, "a", "b"));
        Junction(Path.Combine(paths.Runs, "a", "b", "link"), target);

        var ex = Assert.Throws<DataFolderRefusedException>(() => DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]));
        Assert.Contains("contains a link", ex.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_trusted_child_with_an_extra_entry_is_reset_to_the_protected_list()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Reset();
    }

    [SupportedOSPlatform("windows")]
    private void Reset()
    {
        var paths = NewPaths(out _);
        using var me = WindowsIdentity.GetCurrent();
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]);

        var info = new DirectoryInfo(paths.Layers);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
        bool UsersEntry() => new DirectoryInfo(paths.Layers).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r => r.IdentityReference == users);
        Assert.True(UsersEntry());

        DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]);

        Assert.False(UsersEntry());
        Assert.True(new DirectoryInfo(paths.Layers).GetAccessControl().AreAccessRulesProtected);
    }

    [SupportedOSPlatform("windows")]
    private static void Refused(ConnectorPaths paths, string root, string reason)
    {
        using var me = WindowsIdentity.GetCurrent();
        var ex = Assert.Throws<DataFolderRefusedException>(() => DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]));
        Assert.Equal(root, ex.Path);
        Assert.Contains(reason, ex.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_with_a_refused_folder_exits_non_zero_and_does_not_register_the_service()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var paths = NewPaths(out var root);
        var installer = new FakeInstaller();
        var command = new InstallCommand(() => paths, () => installer, p => throw new DataFolderRefusedException(root, "it is a link (reparse point)"));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = await command.RunAsync(new CommandContext { Args = [], Out = output, Err = error, Paths = paths }, CancellationToken.None);

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains(root, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, installer.Calls);
    }

    private sealed class FakeInstaller : IServiceInstaller
    {
        public int Calls { get; private set; }

        public Task InstallAsync(string executablePath, CancellationToken cancellationToken) { Calls++; return Task.CompletedTask; }

        public Task UninstallAsync(CancellationToken cancellationToken) { Calls++; return Task.CompletedTask; }

        public Task<bool> StartAsync(CancellationToken cancellationToken) { Calls++; return Task.FromResult(true); }
    }
}
