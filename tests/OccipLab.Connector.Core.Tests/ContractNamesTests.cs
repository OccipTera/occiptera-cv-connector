using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OccipLab.Connector.Cli;
using OccipLab.Connector.Cli.Host;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Platform.Ipc;
using OccipLab.Connector.Service;
using OccipLab.Connector.Storage;

namespace OccipLab.Connector.Core.Tests;

/// <summary>
/// The names that the machine, the installer or a stored file sees. Phase 2 of the rebrand renamed the code (projects, folders, namespaces) and nothing
/// else: these stay as they were until the connector's identity is migrated on purpose (phase C), because changing one alone unpairs a machine,
/// orphans the service or breaks an upgrade. If a test here fails, a rename went too far.
/// </summary>
public sealed class ContractNamesTests
{
    [Fact]
    public void The_service_and_its_account_keep_their_names()
    {
        Assert.Equal("OccipLabConnector", ScCommands.ServiceName);
        Assert.Equal("NT SERVICE\\" + ScCommands.ServiceName, ScCommands.Account);
    }

    [Fact]
    public void The_pipe_names_are_the_same_in_the_client_and_the_server()
    {
        Assert.Equal(ScCommands.ServiceName, Defaults.PipeName);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Defaults.PipeName, NamedPipeControlServer.DefaultName);
            Assert.Equal(ScCommands.ServiceName, NamedPipeControlServer.DefaultName);
        }
    }

    [Fact]
    public void The_runner_capability_keeps_its_name()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("cvfoundryTrainingRunner", RunnerCapability.CapabilityName);
        }
    }

    [Fact]
    public void The_data_folder_keeps_its_name_on_Windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(@"C:\ProgramData\OccipLabConnector", ConnectorPaths.ForThisMachine(@"C:\ProgramData").Data);
    }

    [Fact]
    public void The_placeholder_API_address_equals_the_projects_default()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "OccipLab.Connector.Cli", "OccipLab.Connector.Cli.csproj"));
        var match = Regex.Match(csproj, "<ConnectorApiUrl[^>]*>([^<]+)</ConnectorApiUrl>");
        Assert.True(match.Success);
        Assert.Equal(Defaults.PlaceholderApiBaseUrl, match.Groups[1].Value);
    }

    [Fact]
    public void The_shipped_assemblies_keep_the_names_the_installer_and_the_pack_URIs_use()
    {
        Assert.Equal("foundry-connector", typeof(Defaults).Assembly.GetName().Name);
        Assert.Equal("FoundryConnector.Core", typeof(OccipLab.Connector.Api.Json).Assembly.GetName().Name);
        Assert.Equal("FoundryConnector.Platform", typeof(ScCommands).Assembly.GetName().Name);
    }

    [Fact]
    public void The_trusted_keys_are_built_in_and_equal_the_file()
    {
        var keys = TrustedKeys.FromEmbedded();
        Assert.NotEmpty(keys);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "src", "OccipLab.Connector.Cli", "Host", "trusted-keys.json")));
        var fromFile = document.RootElement.GetProperty("keys").EnumerateArray().Select(k => Convert.FromBase64String(k.GetString()!)).ToList();
        Assert.Equal(fromFile.Count, keys.Count);
        foreach (var key in fromFile)
        {
            Assert.Contains(keys, k => k.SequenceEqual(key));
        }
    }

    [Fact]
    public void A_credential_protected_with_the_old_entropy_still_reads()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var secret = Encoding.UTF8.GetBytes("a credential written by the previous release");
        var entropy = Encoding.UTF8.GetBytes("FoundryConnector.credential.v1");
        var blob = ProtectedData.Protect(secret, entropy, DataProtectionScope.LocalMachine);
        Assert.Equal(secret, new DpapiSecretProtector().Unprotect(blob));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OccipLab.Connector.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
