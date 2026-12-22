using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Http;

/// <summary>
/// The connector API over HTTPS (02 sections 3 to 5). The credential is read from the secret store for every request, so a
/// re-pair takes effect without a restart; it is never held in a field and never written to a log line, along with every body,
/// header and URL query. 5xx answers and timeouts are retried with exponential backoff through the clock; the long poll is not
/// retried (a timeout is its normal "nothing yet") and neither is any 4xx. A revoked credential and an update-required answer
/// surface at once, because the connector must stop what it is doing.
/// </summary>
public sealed class ConnectorApiClient(ApiAddress address, HttpClient http, ISecretStore secrets, IClock clock) : IConnectorApi
{
    /// <summary>A client for one fixed address.</summary>
    public ConnectorApiClient(Uri apiBaseUrl, HttpClient http, ISecretStore secrets, IClock clock)
        : this(new ApiAddress(apiBaseUrl), http, secrets, clock)
    {
    }

    private const int MaxRetries = 3;

    private readonly ApiAddress _address = address;
    private readonly HttpClient _http = http;
    private readonly ISecretStore _secrets = secrets;
    private readonly IClock _clock = clock;

    public async Task<PairResponse> PairAsync(PairRequest request, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            "/pair", request, auth: false, retry: false, cancellationToken).ConfigureAwait(false);
        return (await ReadJsonAsync<PairResponse>(response, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken)
    {
        var response = await SendAsync("/heartbeat", request, auth: true, retry: true, cancellationToken).ConfigureAwait(false);
        return (await ReadJsonAsync<HeartbeatResponse>(response, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<Assignment?> NextAssignmentAsync(OfferRequest offer, CancellationToken cancellationToken)
    {
        var response = await SendAsync("/assignments:next", offer, auth: true, retry: false, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            response.Dispose();
            return null;
        }

        return (await ReadJsonAsync<Assignment>(response, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task UnpairAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "/unpair", null, auth: true, retry: false, notFoundAsNull: false, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task ReleaseAsync(string attemptId, ReleaseRequest request, CancellationToken cancellationToken)
    {
        return SendForStatusAsync(
            $"/assignments/{attemptId}/release", request, auth: true, retry: true, cancellationToken);
    }

    public Task StoppedAsync(string attemptId, StoppedRequest request, CancellationToken cancellationToken)
    {
        return SendForStatusAsync(
            $"/assignments/{attemptId}/stopped", request, auth: true, retry: true, cancellationToken);
    }

    public async Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Get, $"/bundles/{role}?platform={Uri.EscapeDataString(platform)}", null,
            auth: true, retry: true, notFoundAsNull: true, cancellationToken).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            return (await ReadJsonAsync<BundleLinks>(response, cancellationToken).ConfigureAwait(false))!;
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task SendForStatusAsync(
        string path, object body, bool auth, bool retry, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(path, body, auth, retry, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(
        string path, object body, bool auth, bool retry, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, Json.Options);
        return await SendAsync(HttpMethod.Post, path, payload, auth, retry, notFoundAsNull: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, byte[]? payload, bool auth, bool retry, bool notFoundAsNull, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await SendOnceAsync(method, path, payload, auth, cancellationToken).ConfigureAwait(false);
                if (retry && IsTransient(response.StatusCode) && attempt < MaxRetries)
                {
                    response.Dispose();
                    attempt++;
                    await _clock.DelayAsync(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (notFoundAsNull && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return response;
                }

                if (!response.IsSuccessStatusCode)
                {
                    var problem = await ReadProblemAsync(response, cancellationToken).ConfigureAwait(false);
                    if (problem is null)
                    {
                        throw new ConnectorApiException(
                            (int)response.StatusCode, $"http.{(int)response.StatusCode}", "the API answered with an error");
                    }

                    throw new ConnectorApiException(problem.status, problem.code, problem.detail);
                }

                return response;
            }
            catch (HttpRequestException ex)
            {
                response?.Dispose();
                if (!retry || attempt >= MaxRetries)
                {
                    throw new ConnectorApiException(0, "http.unreachable", "the API could not be reached", ex);
                }

                attempt++;
                await _clock.DelayAsync(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Every connector route lives under this prefix; a path with a leading slash must not be resolved against the host root.
    private const string RoutePrefix = "/connector/v1";

    private async Task<HttpResponseMessage> SendOnceAsync(HttpMethod method, string path, byte[]? payload, bool auth, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_address.Current.AbsoluteUri.TrimEnd('/') + RoutePrefix + path));
        if (payload is not null)
        {
            request.Content = new ByteArrayContent(payload);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        if (auth)
        {
            var credential = await _secrets.LoadCredentialAsync(cancellationToken).ConfigureAwait(false);
            if (credential is null || credential.Value.IsEmpty)
            {
                throw new ConnectorApiException(0, "http.not_paired", "the machine is not paired");
            }

            request.Headers.TryAddWithoutValidation("Authorization", $"Connector {credential.Value.Reveal()}");
        }

        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsTransient(HttpStatusCode status) => status is >= (HttpStatusCode)500 and <= (HttpStatusCode)599;

    private static async Task<Problem?> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("code", out var code) is false
                || code.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var status = root.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.Number
                ? statusElement.GetInt32()
                : (int)response.StatusCode;
            var detail = root.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
                ? detailElement.GetString()!
                : "the API answered with an error";
            return new Problem(status, code.GetString()!, detail);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(Encoding.UTF8.GetBytes(text), Json.Options);
    }

    private sealed record Problem(int status, string code, string detail);
}
