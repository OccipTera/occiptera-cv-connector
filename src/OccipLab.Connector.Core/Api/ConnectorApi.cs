using System.Text.Json;
using System.Text.Json.Serialization;

namespace OccipLab.Connector.Api;

/// <summary>The connector API (<c>/connector/v1</c>). Every method but <see cref="PairAsync"/> carries the connector credential.</summary>
public interface IConnectorApi
{
    Task<PairResponse> PairAsync(PairRequest request, CancellationToken cancellationToken);

    Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken);

    /// <summary>The long poll: an assignment, or null when the server had nothing within its poll window (HTTP 204).</summary>
    Task<Assignment?> NextAssignmentAsync(OfferRequest offer, CancellationToken cancellationToken);

    /// <summary>Unlinks this machine: the server revokes the calling credential, and only that one (HTTP 204). A second call with the revoked credential is 401 <c>connector.revoked</c>.</summary>
    Task UnpairAsync(CancellationToken cancellationToken);

    Task ReleaseAsync(string attemptId, ReleaseRequest request, CancellationToken cancellationToken);

    Task StoppedAsync(string attemptId, StoppedRequest request, CancellationToken cancellationToken);

    /// <summary>The signed links to a role's bundle (02 section 4), or null when no bundle is published for the role and platform (HTTP 404).</summary>
    Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken);
}

/// <summary>An error the API answered with, mapped to what the connector does about it.</summary>
public sealed class ConnectorApiException(int statusCode, string code, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public int StatusCode { get; } = statusCode;

    /// <summary>The stable problem code, for example <c>connector.revoked</c> or <c>connector.update_required</c>.</summary>
    public string Code { get; } = code;

    public bool Revoked => StatusCode == 401 && Code == "connector.revoked";

    public bool UpdateRequired => StatusCode == 426;
}

public static class Json
{
    /// <summary>camelCase, like the API; unknown fields are ignored so an additive API change never breaks a connector.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
