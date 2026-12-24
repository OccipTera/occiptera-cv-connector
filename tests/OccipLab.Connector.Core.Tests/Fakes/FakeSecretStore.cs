using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>The secret store in memory: a test can see when the loop deletes the credential.</summary>
public sealed class FakeSecretStore : ISecretStore
{
    public Secret? Credential { get; set; }

    public int DeleteCount { get; private set; }

    public Task SaveCredentialAsync(Secret credential, CancellationToken cancellationToken)
    {
        Credential = credential;
        return Task.CompletedTask;
    }

    public Task<Secret?> LoadCredentialAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Credential);

    public Task DeleteCredentialAsync(CancellationToken cancellationToken)
    {
        DeleteCount++;
        Credential = null;
        return Task.CompletedTask;
    }
}
