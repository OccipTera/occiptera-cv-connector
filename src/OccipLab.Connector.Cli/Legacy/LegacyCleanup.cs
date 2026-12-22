using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Paths;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;
using OccipLab.Connector.Storage;

namespace OccipLab.Connector.Cli.Legacy;

/// <summary>
/// Removes the earlier install's data folder after the new one is in place, and revokes its machine credential on the way (best effort).
/// The folder is not trusted: the root is never followed when it is a link (only the link is removed), and when its owner is not SYSTEM,
/// Administrators or the old service nothing is read, sent or deleted and the command fails so the leftover stays visible. For a trusted root the
/// credential is read only from a plain small file under a real config folder, opened once and held exclusively, and is sent only to the address built
/// into this program, never to one read from disk. Whatever the outcome of the call, the files then go, credential first, then everything including
/// the logs. Every outcome is written as a line that holds no secret.
/// </summary>
public sealed class LegacyCleanup(
    string root,
    string apiBaseUrl,
    Func<Uri, ISecretStore, IConnectorApi> apiFactory,
    ISecretProtector protector,
    Func<string, bool> trustedOwner,
    Func<string, string?> treeRefusal,
    Func<bool> isAdministrator,
    Action<string> log)
{
    /// <summary>The credential file is a short token: anything larger is not one.</summary>
    internal const long MaxCredentialBytes = 64 * 1024;

    private const long MaxConfigBytes = 1024 * 1024;

    private static readonly TimeSpan UnpairTimeout = TimeSpan.FromSeconds(10);

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!isAdministrator())
        {
            log("Run this as an administrator; nothing was touched.");
            return ExitCodes.NeedsAdministrator;
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(root);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            log("There is no earlier install's data folder; nothing to remove.");
            return ExitCodes.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("The earlier install's data folder could not be examined; it was left as it is.");
            return ExitCodes.Failed;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            var linkGone = DataFolderCleaner.RemoveLinkOnly(root); // only the link, never walked: what it points at is not ours, and a real folder swapped in is refused
            log(linkGone
                ? "The earlier install's data folder was a link; the link was removed and its target was not touched."
                : "The earlier install's data folder is a link that could not be removed.");
            return linkGone ? ExitCodes.Ok : ExitCodes.Failed;
        }

        if (!trustedOwner(root))
        {
            log("The earlier install's data folder was not removed: its owner is not SYSTEM, Administrators or the old service, so nothing in it was read or sent. "
                + "Find out who created it, then remove it as an administrator.");
            return ExitCodes.Failed;
        }

        if (treeRefusal(root) is { } refusal)
        {
            log($"The earlier install's data folder {root} was not removed: {refusal}. Nothing in it was read, sent or deleted. "
                + "Find out who created it, then remove it as an administrator.");
            return ExitCodes.Failed;
        }

        try
        {
            log(await TryRevokeAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Whatever goes wrong with the revoke, the files must still go; the type is logged, never the message (it could hold a secret).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            log($"The earlier credential was not revoked here: an unexpected error ({ex.GetType().Name}). Remove the machine in the web app.");
        }

        var config = Path.Combine(root, "config");
        var credential = Path.Combine(config, "credential.bin");
        if (!IsUnsafe(config) && !DataFolderCleaner.RemoveEntry(credential))
        {
            log("The earlier credential file could not be removed.");
        }

        var left = DataFolderCleaner.RemoveAll(root);
        if (left == 0)
        {
            log("The earlier install's data folder is removed.");
            return ExitCodes.Ok;
        }

        log($"The earlier install's data folder is not fully removed: {left} item(s) are left (in use?). Run this command again, or restart the computer first.");
        return ExitCodes.Failed;
    }

    private async Task<string> TryRevokeAsync(CancellationToken cancellationToken)
    {
        const string skipped = "The earlier credential was not revoked here: ";
        if (ApiUrlPolicy.IsPlaceholder(apiBaseUrl) || !Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var api) || api.Scheme != Uri.UriSchemeHttps)
        {
            return skipped + "this copy has no real API address. Remove the machine in the web app.";
        }

        var config = Path.Combine(root, "config");
        var credentialPath = Path.Combine(config, "credential.bin");
        if (IsUnsafe(config) || !IsPlainFile(credentialPath, MaxCredentialBytes))
        {
            return skipped + "there is no plain credential file.";
        }

        var hostCheck = CheckOldHost(Path.Combine(config, "config.json"), api);
        if (hostCheck is not null)
        {
            return skipped + hostCheck;
        }

        byte[]? blob = null;
        byte[]? plain = null;
        try
        {
            // Opened once and held exclusively: what was checked is what is read, and nothing can swap it in between.
            await using (var stream = new FileStream(credentialPath, FileMode.Open, FileAccess.Read, FileShare.None, 4096, useAsync: true))
            {
                if (!HandleIsAt(stream, credentialPath))
                {
                    return skipped + "there is no plain credential file.";
                }

                if (stream.Length is <= 0 or > MaxCredentialBytes)
                {
                    return skipped + "there is no plain credential file.";
                }

                blob = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(blob, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                plain = protector.Unprotect(blob);
            }
            catch (CryptographicException)
            {
                return skipped + "the file cannot be read on this computer.";
            }

            var text = Encoding.UTF8.GetString(plain);
            if (string.IsNullOrWhiteSpace(text))
            {
                return skipped + "the file holds no credential.";
            }

            var store = new MemorySecretStore(new Secret(text));
            return await UnpairAsync(api, store, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return skipped + "the file could not be read.";
        }
        finally
        {
            if (blob is not null)
            {
                CryptographicOperations.ZeroMemory(blob);
            }

            if (plain is not null)
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    private async Task<string> UnpairAsync(Uri api, ISecretStore store, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(UnpairTimeout);
        try
        {
            await apiFactory(api, store).UnpairAsync(timeout.Token).ConfigureAwait(false);
            return "The earlier credential is revoked.";
        }
        catch (ConnectorApiException ex) when (ex.Revoked)
        {
            return "The earlier credential was already revoked.";
        }
        catch (ConnectorApiException ex)
        {
            return $"The API did not revoke the earlier credential (status {ex.StatusCode}). Remove the machine in the web app.";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return "The API could not be reached, so the earlier credential was not revoked. Remove the machine in the web app.";
        }
    }

    /// <summary>Null when the old configuration names the same host as this build's address (or names none); otherwise the reason not to call.</summary>
    private static string? CheckOldHost(string configPath, Uri api)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(configPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the old configuration could not be read.";
        }

        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || new FileInfo(configPath).Length > MaxConfigBytes)
        {
            return "the old configuration is not a plain file.";
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(configPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "the old configuration is not understood.";
            }

            if (!document.RootElement.TryGetProperty("apiBaseUrl", out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return Uri.TryCreate(text, UriKind.Absolute, out var old) && string.Equals(old.Host, api.Host, StringComparison.OrdinalIgnoreCase)
                ? null
                : "the old configuration names a different API host.";
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return "the old configuration is not understood.";
        }
    }

    /// <summary>True when the folder is a link, is not a folder, or cannot be inspected; a folder that is not there is not unsafe (there is nothing in it to read).</summary>
    // The opened handle must be the very file asked for: if a link was swapped in after the check, the final path of the handle is somewhere else.
    private static bool HandleIsAt(FileStream stream, string expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        // Compared by its last three segments (data folder, config, file): a short 8.3 spelling of a parent folder must not fail the check.
        var actual = FinalPath.Of(stream.SafeFileHandle);
        return actual is not null && LastSegments(actual).SequenceEqual(LastSegments(Path.GetFullPath(expected)), StringComparer.OrdinalIgnoreCase);
    }

    private static string[] LastSegments(string path) =>
        path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).TakeLast(3).ToArray();

    private static bool IsUnsafe(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsPlainFile(string path, long maxBytes)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                return false;
            }

            var length = new FileInfo(path).Length;
            return length > 0 && length <= maxBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The credential held in memory for the one call; it is never saved anywhere.</summary>
    private sealed class MemorySecretStore(Secret credential) : ISecretStore
    {
        public Task SaveCredentialAsync(Secret value, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Secret?> LoadCredentialAsync(CancellationToken cancellationToken) => Task.FromResult<Secret?>(credential);

        public Task DeleteCredentialAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
