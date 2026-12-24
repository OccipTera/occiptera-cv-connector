using System.Diagnostics;
using System.Security.Principal;
using OccipLab.Connector.Api;
using OccipLab.Connector.Cli;
using OccipLab.Connector.Cli.Legacy;
using OccipLab.Connector.Legacy;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;
using OccipLab.Connector.Storage;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The clean-up of the earlier install's data folder (#411): the credential is revoked only under every trust condition and only at the built-in
/// address; the files go either way; a link is removed as a link and never followed; no line printed holds the credential.
/// </summary>
public sealed class LegacyCleanupTests : IDisposable
{
    private const string Credential = "cvfc_planted-credential-value-123";
    private static readonly Uri BuiltIn = new("https://api.occiplab-test.net");

    private readonly string _programData = Path.Combine(Path.GetTempPath(), "lc-" + Guid.NewGuid().ToString("N"));
    private readonly string _canary;
    private readonly List<string> _log = [];

    public LegacyCleanupTests()
    {
        _canary = Path.Combine(_programData, "canary");
        Directory.CreateDirectory(_canary);
        File.WriteAllText(Path.Combine(_canary, "keep.txt"), "keep");
    }

    private string Root => LegacyInstall.DataRoot(_programData);

    public void Dispose()
    {
        // Links first, so deleting the temp folder never reaches the canary through one.
        foreach (var entry in SafeEntries(_programData))
        {
            DataFolderCleaner.RemoveAll(entry);
        }

        DataFolderCleaner.RemoveAll(_programData);
        GC.SuppressFinalize(this);
    }

    private static List<string> SafeEntries(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder).ToList() : [];

    private void Plant(string? configJson = null)
    {
        Directory.CreateDirectory(Path.Combine(Root, "config"));
        Directory.CreateDirectory(Path.Combine(Root, "logs"));
        Directory.CreateDirectory(Path.Combine(Root, "layers", "l1"));
        File.WriteAllBytes(Path.Combine(Root, "config", "credential.bin"), System.Text.Encoding.UTF8.GetBytes(Credential));
        File.WriteAllText(Path.Combine(Root, "logs", "connector.log"), "a log line");
        File.WriteAllText(Path.Combine(Root, "layers", "l1", "x.bin"), "x");
        if (configJson is not null)
        {
            File.WriteAllText(Path.Combine(Root, "config", "config.json"), configJson);
        }
    }

    private static void Junction(string link, string target)
    {
        var info = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, "the junction could not be made");
    }

    private LegacyCleanup Cleanup(FakeApi api, bool admin = true, bool trusted = true, string? refusal = null, string apiUrl = "https://api.occiplab-test.net") =>
        new(Root, apiUrl, (uri, store) => { api.Address = uri; api.Store = store; return api; }, new ClearSecretProtector(), _ => trusted, _ => refusal, () => admin, _log.Add);

    private string Log => string.Join('\n', _log);

    [Fact]
    public async Task A_trusted_folder_is_revoked_once_at_the_built_in_address_and_then_removed_with_its_logs()
    {
        Plant();
        var api = new FakeApi();

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(1, api.Calls);
        Assert.Equal(BuiltIn, api.Address);
        Assert.Equal(Credential, api.CredentialSent);
        Assert.False(Directory.Exists(Root));
        Assert.Contains("revoked", Log);
        AssertNoSecret();
    }

    [Fact]
    public async Task A_junction_inside_the_tree_is_removed_as_a_link_and_its_target_survives()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        Junction(Path.Combine(Root, "layers", "jump"), _canary);

        var code = await Cleanup(new FakeApi()).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.False(Directory.Exists(Root));
        Assert.True(File.Exists(Path.Combine(_canary, "keep.txt")));
    }

    [Fact]
    public async Task A_junction_as_the_config_folder_is_never_read_and_its_target_survives()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(Root);
        File.WriteAllBytes(Path.Combine(_canary, "credential.bin"), System.Text.Encoding.UTF8.GetBytes(Credential));
        Junction(Path.Combine(Root, "config"), _canary);
        var api = new FakeApi();

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, api.Calls);
        Assert.False(Directory.Exists(Root));
        Assert.True(File.Exists(Path.Combine(_canary, "credential.bin")));
        Assert.True(File.Exists(Path.Combine(_canary, "keep.txt")));
    }

    [Fact]
    public async Task A_root_that_is_a_junction_loses_only_the_link()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Junction(Root, _canary);
        var api = new FakeApi();

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, api.Calls);
        Assert.False(Directory.Exists(Root));
        Assert.True(File.Exists(Path.Combine(_canary, "keep.txt")));
    }

    [Fact]
    public async Task A_folder_with_an_untrusted_owner_is_left_whole_with_no_call_and_fails()
    {
        Plant();
        var api = new FakeApi();

        var code = await Cleanup(api, trusted: false).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal(0, api.Calls);
        Assert.True(File.Exists(Path.Combine(Root, "config", "credential.bin")));
        Assert.True(File.Exists(Path.Combine(Root, "logs", "connector.log")));
        Assert.True(File.Exists(Path.Combine(Root, "layers", "l1", "x.bin")));
        Assert.Contains("not removed", Log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("owner is not", Log);
        Assert.Contains("administrator", Log);
        Assert.NotNull(LegacyLeftover.Describe(_programData)); // doctor keeps showing it
        AssertNoSecret();
    }

    [Fact]
    public async Task A_root_that_is_a_junction_with_an_untrusted_owner_still_loses_only_the_link()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Junction(Root, _canary);
        var api = new FakeApi();

        var code = await Cleanup(api, trusted: false).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, api.Calls);
        Assert.False(Directory.Exists(Root));
        Assert.True(File.Exists(Path.Combine(_canary, "keep.txt")));
    }

    [Fact]
    public async Task An_unexpected_failure_of_the_revoke_means_not_revoked_and_the_files_still_go()
    {
        Plant();
        var api = new FakeApi { Throws = new InvalidOperationException("boom " + Credential) };

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.False(Directory.Exists(Root));
        Assert.Contains("not revoked", Log);
        Assert.Contains("InvalidOperationException", Log);
        AssertNoSecret();
    }

    [Fact]
    public async Task A_cancelled_run_is_not_swallowed_by_the_revoke_step()
    {
        Plant();
        using var cts = new CancellationTokenSource();
        var api = new FakeApi { Throws = new OperationCanceledException(cts.Token) };
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cleanup(api).RunAsync(cts.Token));
    }

    [Fact]
    public async Task The_credential_is_held_open_exclusively_while_it_is_read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        var api = new FakeApi { OnCall = () => Assert.Throws<IOException>(() => File.OpenRead(Path.Combine(Root, "config", "credential.bin")).Dispose()) };

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public void A_read_only_folder_is_cleared_and_removed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        File.SetAttributes(Path.Combine(Root, "layers", "l1"), FileAttributes.ReadOnly | FileAttributes.Directory);

        Assert.Equal(0, DataFolderCleaner.RemoveAll(Root));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public async Task A_placeholder_address_sends_nothing_and_the_files_still_go()
    {
        Plant();
        var api = new FakeApi();

        var code = await Cleanup(api, apiUrl: "https://api.occiplab.example").RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, api.Calls);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public async Task An_old_configuration_naming_another_host_sends_nothing()
    {
        Plant("{\"apiBaseUrl\":\"https://elsewhere.test\"}");
        var api = new FakeApi();

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, api.Calls);
        Assert.False(Directory.Exists(Root));
        Assert.Contains("different API host", Log);
    }

    [Fact]
    public async Task An_old_configuration_naming_the_same_host_still_revokes()
    {
        Plant("{\"apiBaseUrl\":\"https://API.occiplab-test.net/x\"}");
        var api = new FakeApi();

        await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public async Task A_credential_file_over_the_size_limit_is_not_read()
    {
        Plant();
        File.WriteAllBytes(Path.Combine(Root, "config", "credential.bin"), new byte[(64 * 1024) + 1]);
        var api = new FakeApi();

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, api.Calls);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public async Task An_unreachable_api_still_lets_the_files_go_with_exit_zero()
    {
        Plant();
        var api = new FakeApi { Throws = new HttpRequestException("down") };

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.False(Directory.Exists(Root));
        Assert.Contains("could not be reached", Log);
    }

    [Fact]
    public async Task An_already_revoked_credential_is_reported_and_the_files_go()
    {
        Plant();
        var api = new FakeApi { Throws = new ConnectorApiException(401, "connector.revoked", "revoked") };

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("already revoked", Log);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public async Task A_locked_file_is_reported_and_the_folder_stays_for_doctor_to_show()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        using var held = new FileStream(Path.Combine(Root, "logs", "connector.log"), FileMode.Open, FileAccess.Read, FileShare.None);

        var code = await Cleanup(new FakeApi()).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Failed, code);
        Assert.True(Directory.Exists(Root));
        Assert.Contains("item(s) are left", Log);
        Assert.False(File.Exists(Path.Combine(Root, "config", "credential.bin")));
        Assert.NotNull(LegacyLeftover.Describe(_programData));
        AssertNoSecret();
    }

    [Fact]
    public async Task Without_administrator_rights_it_is_refused_and_nothing_is_touched()
    {
        Plant();
        var api = new FakeApi();

        var code = await Cleanup(api, admin: false).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.NeedsAdministrator, code);
        Assert.Equal(0, api.Calls);
        Assert.True(File.Exists(Path.Combine(Root, "config", "credential.bin")));
        Assert.True(File.Exists(Path.Combine(Root, "logs", "connector.log")));
    }

    [Fact]
    public async Task With_no_old_folder_it_does_nothing_and_exits_zero_and_doctor_says_nothing()
    {
        var api = new FakeApi();

        var code = await Cleanup(api).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, api.Calls);
        Assert.Null(LegacyLeftover.Describe(_programData));
    }

    [Fact]
    public void Doctor_names_the_command_when_the_old_folder_is_there()
    {
        Plant();

        var line = LegacyLeftover.Describe(_programData);

        Assert.NotNull(line);
        Assert.Contains("occiplab-connector cleanup-legacy", line);
        Assert.Contains("administrator", line);
    }

    [Fact]
    public void Remove_all_clears_read_only_files_and_leaves_no_root()
    {
        Plant();
        File.SetAttributes(Path.Combine(Root, "layers", "l1", "x.bin"), FileAttributes.ReadOnly);

        Assert.Equal(0, DataFolderCleaner.RemoveAll(Root));
        Assert.False(Directory.Exists(Root));
        Assert.Equal(0, DataFolderCleaner.RemoveAll(Root)); // again: nothing to do
    }

    [Fact]
    public void A_folder_made_by_the_current_user_is_trusted_only_when_that_user_is_the_service_or_an_administrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(Root);
        var me = WindowsIdentity.GetCurrent().User!;
        var stranger = new SecurityIdentifier("S-1-5-80-1-2-3-4-5");

        Assert.True(DataFolderSecurity.IsTrustedOwner(Root, me)); // the owner is this user, passed as the service SID
        Assert.Equal(new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator), DataFolderSecurity.IsTrustedOwner(Root, stranger));
        Assert.False(DataFolderSecurity.IsTrustedOwner(Path.Combine(_programData, "missing"), me));
    }

    [Fact]
    public void The_root_owner_check_ignores_what_is_inside_but_refuses_a_link_or_a_missing_folder()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        Junction(Path.Combine(Root, "layers", "jump"), _canary);
        var me = WindowsIdentity.GetCurrent().User!;

        Assert.True(DataFolderSecurity.IsRootOwnerTrusted(Root, me));
        Assert.False(DataFolderSecurity.IsRootOwnerTrusted(Path.Combine(_programData, "missing"), me));
        Assert.False(DataFolderSecurity.IsRootOwnerTrusted(Path.Combine(Root, "layers", "jump"), me));
    }

    [Fact]
    public void A_link_is_never_a_trusted_owner_whoever_its_target_belongs_to()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Junction(Root, _canary);

        Assert.False(DataFolderSecurity.IsTrustedOwner(Root, WindowsIdentity.GetCurrent().User!));
    }

    [Fact]
    public async Task A_tree_the_inspection_refuses_is_left_whole_and_fails_without_a_call()
    {
        Plant();
        var api = new FakeApi();

        var code = await Cleanup(api, refusal: "it contains a folder owned by an untrusted account").RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal(0, api.Calls);
        Assert.True(File.Exists(Path.Combine(Root, "config", "credential.bin")));
        Assert.True(File.Exists(Path.Combine(Root, "logs", "connector.log")));
        Assert.Contains("untrusted", Log);
        Assert.Contains(Root, Log);
        Assert.NotNull(LegacyLeftover.Describe(_programData));
        AssertNoSecret();
    }

    [Fact]
    public void Link_only_removal_refuses_a_real_folder_swapped_in_for_the_link_and_walks_nothing()
    {
        Plant();

        Assert.False(DataFolderCleaner.RemoveLinkOnly(Root));
        Assert.True(File.Exists(Path.Combine(Root, "layers", "l1", "x.bin")));
        Assert.True(DataFolderCleaner.RemoveLinkOnly(Path.Combine(_programData, "missing")));
    }

    [Fact]
    public void Link_only_removal_takes_a_junction_and_leaves_its_target()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Junction(Root, _canary);

        Assert.True(DataFolderCleaner.RemoveLinkOnly(Root));
        Assert.False(Directory.Exists(Root));
        Assert.True(File.Exists(Path.Combine(_canary, "keep.txt")));
    }

    [Fact]
    public async Task A_root_that_is_a_link_goes_alone_through_the_link_only_path()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Junction(Root, _canary);

        var code = await Cleanup(new FakeApi()).RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, code);
        Assert.False(Directory.Exists(Root));
        Assert.True(File.Exists(Path.Combine(_canary, "keep.txt")));
    }

    [Fact]
    public void A_nested_folder_owned_by_an_untrusted_account_inside_a_trusted_root_is_refused()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        var stranger = new SecurityIdentifier("S-1-5-80-1-2-3-4-5");

        // The folders and files here are owned by whoever runs the test; trusting only a stranger makes every one of them untrusted.
        var reason = DataFolderSecurity.InspectTreeForRemoval(Root, [stranger]);

        Assert.NotNull(reason);
        Assert.Contains("owned", reason);
    }

    [Fact]
    public void A_nested_folder_that_users_may_write_to_is_refused_even_when_its_owner_is_trusted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        var me = WindowsIdentity.GetCurrent().User!;
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var nested = new DirectoryInfo(Path.Combine(Root, "layers", "l1"));
        var security = nested.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(users, System.Security.AccessControl.FileSystemRights.Modify,
            System.Security.AccessControl.InheritanceFlags.None, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        nested.SetAccessControl(security);
        var trusted = new HashSet<SecurityIdentifier> { me, new(WellKnownSidType.BuiltinAdministratorsSid, null), new(WellKnownSidType.LocalSystemSid, null) };

        var reason = DataFolderSecurity.InspectTreeForRemoval(Root, trusted);

        Assert.NotNull(reason);
        Assert.Contains("write", reason);
    }

    [Fact]
    public void A_junction_inside_a_trusted_tree_is_not_entered_by_the_inspection()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Plant();
        Junction(Path.Combine(Root, "layers", "jump"), _canary);
        var me = WindowsIdentity.GetCurrent().User!;
        var trusted = new HashSet<SecurityIdentifier> { me, new(WellKnownSidType.BuiltinAdministratorsSid, null), new(WellKnownSidType.LocalSystemSid, null) };

        Assert.Null(DataFolderSecurity.InspectTreeForRemoval(Root, trusted));
    }

    private void AssertNoSecret() => Assert.DoesNotContain(Credential, Log, StringComparison.Ordinal);

    private sealed class FakeApi : IConnectorApi
    {
        public int Calls { get; private set; }

        public Uri? Address { get; set; }

        public ISecretStore? Store { get; set; }

        public string? CredentialSent { get; private set; }

        public Exception? Throws { get; init; }

        public Action? OnCall { get; init; }

        public async Task UnpairAsync(CancellationToken cancellationToken)
        {
            Calls++;
            OnCall?.Invoke();
            CredentialSent = (await Store!.LoadCredentialAsync(cancellationToken))?.Reveal();
            if (Throws is not null)
            {
                throw Throws;
            }
        }

        public Task<PairResponse> PairAsync(PairRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Assignment?> NextAssignmentAsync(OfferRequest offer, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseAsync(string attemptId, ReleaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task StoppedAsync(string attemptId, StoppedRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
