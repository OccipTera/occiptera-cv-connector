using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Service;

namespace OccipLab.Connector.Core.Tests;

public sealed class PathsAndServiceTests
{
    [Fact]
    public void Windows_folders_sit_under_one_root()
    {
        var paths = ConnectorPaths.ForThisMachine(OperatingSystem.IsWindows() ? @"C:\ProgramData" : null);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("/var/lib/occiplab-connector", paths.Data);
            Assert.Equal("/etc/occiplab-connector", paths.Config);
            return;
        }

        Assert.Equal(@"C:\ProgramData\OccipLabConnector", paths.Data);
        Assert.StartsWith(paths.Data, paths.Config, StringComparison.Ordinal);
        Assert.StartsWith(paths.Data, paths.Logs, StringComparison.Ordinal);
        Assert.StartsWith(paths.Data, paths.Runs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("Tracking")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("1abc")]
    public void A_role_that_is_not_a_short_lowercase_name_is_refused(string role)
    {
        var paths = new ConnectorPaths("d", "c", "l");
        Assert.Throws<ArgumentException>(() => paths.RoleCache(role));
        Assert.Throws<ArgumentException>(() => paths.RoleModels(role));
    }

    [Fact]
    public void A_good_role_stays_inside_its_folder()
    {
        var paths = new ConnectorPaths("d", "c", "l");
        Assert.Equal(Path.Combine("d", "cache", "tracking"), paths.RoleCache("tracking"));
        Assert.Equal(Path.Combine("d", "models", "training"), paths.RoleModels("training"));
    }

    [Fact]
    public void The_install_commands_register_a_virtual_account_service_with_restarts()
    {
        var exe = OperatingSystem.IsWindows() ? @"C:\Program Files\OccipLab Connector\occiplab-connector.exe" : "/opt/fc/occiplab-connector";
        var commands = ScCommands.Install(exe);

        var create = commands[0];
        Assert.Equal("create", create[0]);
        Assert.Contains("NT SERVICE\\OccipLabConnector", create);
        Assert.Contains("delayed-auto", create);
        Assert.Contains($"\"{exe}\" run --service", create);
        Assert.DoesNotContain(commands, c => c.Contains("LocalSystem"));
        Assert.Contains(commands, c => c[0] == "failure" && c.Any(a => a.StartsWith("restart/", StringComparison.Ordinal)));
        // A clean stop (the tray's Exit) must not count as a failure: with failureflag a non-zero exit would restart the service.
        Assert.DoesNotContain(commands, c => c[0] == "failureflag");
        Assert.Contains(commands, c => c[0] == "sidtype");

        // The visible name reaches sc.exe as the service's display name and description.
        var displayName = Array.IndexOf(create, "DisplayName=");
        Assert.True(displayName >= 0 && create[displayName + 1] == "OccipLab Connector");
        var description = commands.First(c => c[0] == "description");
        Assert.Equal("Runs OccipLab work on this computer's NVIDIA GPU. It only ever connects out to your account.", description[description.Length - 1]);
    }

    [Theory]
    [InlineData("relative.exe")]
    [InlineData("C:\\a\"b\\x.exe")]
    public void An_unsafe_program_path_is_refused(string path)
    {
        Assert.Throws<ServiceInstallException>(() => ScCommands.Install(path));
    }

    [Fact]
    public async Task Install_without_administrator_rights_runs_nothing()
    {
        var calls = 0;
        var installer = new ScServiceInstaller((_, _) => { calls++; return Task.FromResult(0); }, () => false);
        var exe = OperatingSystem.IsWindows() ? @"C:\fc\fc.exe" : "/opt/fc/fc";

        var ex = await Assert.ThrowsAsync<ServiceInstallException>(() => installer.InstallAsync(exe, CancellationToken.None));

        Assert.Contains("administrator", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_failure_part_way_removes_what_was_created()
    {
        var seen = new List<string>();
        var installer = new ScServiceInstaller((args, _) =>
        {
            seen.Add(args[0]);
            return Task.FromResult(args[0] == "failure" ? 5 : 0);
        }, () => true);
        var exe = OperatingSystem.IsWindows() ? @"C:\fc\fc.exe" : "/opt/fc/fc";

        await Assert.ThrowsAsync<ServiceInstallException>(() => installer.InstallAsync(exe, CancellationToken.None));

        Assert.Equal(["create", "description", "failure", "stop", "delete"], seen);
    }

    [Fact]
    public async Task The_service_gets_the_dotnet_diagnostics_turned_off()
    {
        IReadOnlyList<string>? written = null;
        var installer = new ScServiceInstaller((_, _) => Task.FromResult(0), () => true, e => written = e);
        var exe = OperatingSystem.IsWindows() ? @"C:\fc\fc.exe" : "/opt/fc/fc";

        await installer.InstallAsync(exe, CancellationToken.None);

        Assert.NotNull(written);
        Assert.Contains("DOTNET_EnableDiagnostics=0", written);
        Assert.Contains("DOTNET_EnableDiagnostics_IPC=0", written);
        Assert.Contains("DOTNET_EnableDiagnostics_Debugger=0", written);
        Assert.Contains("DOTNET_EnableDiagnostics_Profiler=0", written);
        Assert.Equal(@"SYSTEM\CurrentControlSet\Services\OccipLabConnector", ScCommands.ServiceRegistryKey);
    }

    [Fact]
    public async Task A_failure_writing_the_environment_removes_what_was_created()
    {
        var seen = new List<string>();
        var installer = new ScServiceInstaller((args, _) => { seen.Add(args[0]); return Task.FromResult(0); }, () => true,
            _ => throw new UnauthorizedAccessException());
        var exe = OperatingSystem.IsWindows() ? @"C:\fc\fc.exe" : "/opt/fc/fc";

        await Assert.ThrowsAsync<ServiceInstallException>(() => installer.InstallAsync(exe, CancellationToken.None));

        Assert.Equal(["create", "description", "failure", "sidtype", "stop", "delete"], seen);
    }

    [Fact]
    public async Task Uninstall_tries_both_steps_even_if_the_service_is_not_running()
    {
        var seen = new List<string>();
        var installer = new ScServiceInstaller((args, _) => { seen.Add(args[0]); return Task.FromResult(1062); }, () => true);

        await installer.UninstallAsync(CancellationToken.None);

        Assert.Equal(["stop", "delete"], seen);
    }

    [Fact]
    public void The_service_account_has_the_well_known_derived_sid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var sid = DataFolderSecurity.ServiceSid("OccipLabConnector");
        Assert.StartsWith("S-1-5-80-", sid.Value, StringComparison.Ordinal);
        Assert.Equal(sid, DataFolderSecurity.ServiceSid("occiplabconnector"));
    }

    [Fact]
    public void The_data_folder_does_not_inherit_and_does_not_admit_users()
    {
        if (OperatingSystem.IsWindows())
        {
            CheckDataFolderAccess();
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CheckDataFolderAccess()
    {
        var root = Path.Combine(Path.GetTempPath(), "fc-acl-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new ConnectorPaths(Path.Combine(root, "data"), Path.Combine(root, "data", "config"), Path.Combine(root, "data", "logs"));
            using var me = WindowsIdentity.GetCurrent();
            DataFolderSecurity.Apply(paths, me.User!, me.User!, [me.User!]); // not elevated here, so the owner is the current user

            var data = new DirectoryInfo(paths.Data).GetAccessControl();
            Assert.True(data.AreAccessRulesProtected);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var dataRules = data.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
            Assert.DoesNotContain(dataRules, r => r.IdentityReference == users);

            var logRules = new DirectoryInfo(paths.Logs).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
            Assert.Contains(logRules, r => r.IdentityReference == users && (r.FileSystemRights & FileSystemRights.WriteData) == 0);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
