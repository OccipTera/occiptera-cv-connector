using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Storage;

/// <summary>Turns the credential into bytes that are safe to leave on disk, and back.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plain);

    byte[] Unprotect(byte[] protectedBytes);
}

/// <summary>
/// Windows: DPAPI with machine scope, so the service account can read what the installer's pairing wrote and a person signed in to the
/// same computer cannot read it without the file ACL. The file's ACL (service account and Administrators only) is the second layer.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Mixed in so the blob is useless to any other program that uses DPAPI machine scope.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FoundryConnector.credential.v1");

    public byte[] Protect(byte[] plain) =>
        ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);

    public byte[] Unprotect(byte[] protectedBytes) =>
        ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.LocalMachine);
}

/// <summary>Linux: no OS-level key store is assumed; the protection is the file's permissions (0600, owned by the service user).</summary>
public sealed class ClearSecretProtector : ISecretProtector
{
    public byte[] Protect(byte[] plain) => plain;

    public byte[] Unprotect(byte[] protectedBytes) => protectedBytes;
}

/// <summary>
/// The credential on disk, in one file under the connector's config folder. Written to a temporary file and moved into place so a
/// crash never leaves half a credential; on Linux the file is created with mode 0600 before any byte is written. Never <c>config.json</c>.
/// </summary>
public sealed class FileSecretStore(string path, ISecretProtector protector) : ISecretStore
{
    public async Task SaveCredentialAsync(Secret credential, CancellationToken cancellationToken)
    {
        if (credential.IsEmpty)
        {
            throw new ArgumentException("There is no credential to save.", nameof(credential));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        var plain = Encoding.UTF8.GetBytes(credential.Reveal());
        try
        {
            var data = protector.Protect(plain);
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    public async Task<Secret?> LoadCredentialAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var data = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        byte[] plain;
        try
        {
            plain = protector.Unprotect(data);
        }
        catch (CryptographicException)
        {
            return null; // not readable here (another machine or account): the same as not paired
        }

        try
        {
            var text = Encoding.UTF8.GetString(plain);
            return string.IsNullOrEmpty(text) ? null : new Secret(text);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public Task DeleteCredentialAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Picks the protector for this operating system.</summary>
public static class SecretStoreFactory
{
    public static ISecretStore Create(IPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ISecretProtector protector = OperatingSystem.IsWindows() ? new DpapiSecretProtector() : new ClearSecretProtector();
        return new FileSecretStore(Path.Combine(paths.Config, "credential.bin"), protector);
    }
}
