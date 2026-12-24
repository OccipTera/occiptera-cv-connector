using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using OccipLab.Connector.Storage;

namespace OccipLab.Connector.Legacy;

/// <summary>
/// Every name of the connector's earlier install that the current program still needs, in one place: the data folder, the service, the default
/// program folder, the command, and the entropy its credential file was protected with. Nothing else in the program spells them. The data root is
/// fixed: no argument or environment variable can point the clean-up anywhere else (<c>programData</c> exists for tests only).
/// </summary>
public static class LegacyInstall
{
    public const string DataFolderName = "FoundryConnector";

    public const string ServiceName = "FoundryConnector";

    public const string ProgramFolderName = "Foundry Connector";

    public const string CliName = "foundry-connector";

    public const string CredentialEntropy = "FoundryConnector.credential.v1";

    /// <summary>The old data root under <c>%ProgramData%</c>. <paramref name="programData"/> is for tests.</summary>
    public static string DataRoot(string? programData = null) =>
        Path.Combine(programData ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), DataFolderName);
}

/// <summary>Reads the old credential file: DPAPI with machine scope and the old entropy. Only unprotecting is offered; nothing new is written this way.</summary>
[SupportedOSPlatform("windows")]
public sealed class LegacyDpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes(LegacyInstall.CredentialEntropy);

    public byte[] Protect(byte[] plain) => throw new NotSupportedException("the old credential format is read, never written");

    public byte[] Unprotect(byte[] protectedBytes) =>
        ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.LocalMachine);
}
