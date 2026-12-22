using System.Net;
using System.Text;
using OccipLab.Connector.Api;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Http;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests.Http;

/// <summary>
/// The HTTP the client sees: a queue of canned answers, and every request recorded so a test can check the header, the body and
/// the order. A test can also make a request fail like a dropped connection.
/// </summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    public sealed record Canned(HttpStatusCode Status, string Body);

    public Queue<Canned> Answers { get; } = [];

    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> AuthorizationHeaders { get; } = [];

    public List<string> Bodies { get; } = [];

    /// <summary>How many requests fail with a connection error before they go through.</summary>
    public int FailuresBeforeSuccess { get; set; }

    public void Enqueue(HttpStatusCode status, string body) => Answers.Enqueue(new Canned(status, body));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        AuthorizationHeaders.Add(request.Headers.Authorization?.ToString() ?? "<none>");
        Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));

        // A dropped connection happens before any answer is read, whether or not one is queued.
        if (FailuresBeforeSuccess > 0)
        {
            FailuresBeforeSuccess--;
            throw new HttpRequestException("the connection dropped");
        }

        if (Answers.Count == 0)
        {
            throw new InvalidOperationException("the fake handler has no answer queued");
        }

        var canned = Answers.Dequeue();
        return new HttpResponseMessage(canned.Status)
        {
            Content = new StringContent(canned.Body, Encoding.UTF8, "application/json"),
        };
    }
}

public class ConnectorApiClientTests : IDisposable
{
    private const string Credential = "cvfc_PL1.AG1.credential-value";

    private readonly FakeHttpHandler _handler = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly FakeClock _clock = new() { AutoAdvance = true };
    private readonly ConnectorApiClient _client;

    public ConnectorApiClientTests()
    {
        _secrets.Credential = new Secret(Credential);
        _client = new ConnectorApiClient(new Uri("https://api.example.com/"), new HttpClient(_handler), _secrets, _clock);
    }

    public void Dispose()
    {
        _handler.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string Problem(int status, string code, string detail) =>
        $$"""{ "status": {{status}}, "code": "{{code}}", "detail": "{{detail}}" }""";

    [Fact]
    public async Task Unpair_posts_to_unpair_with_the_connector_credential_and_no_body()
    {
        _handler.Enqueue(HttpStatusCode.NoContent, string.Empty);

        await _client.UnpairAsync(CancellationToken.None);

        var request = _handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.example.com/connector/v1/unpair", request.RequestUri!.ToString());
        Assert.Equal($"Connector {Credential}", _handler.AuthorizationHeaders.Single());
        Assert.Equal(string.Empty, _handler.Bodies.Single());
    }

    [Fact]
    public async Task Unpair_with_a_revoked_credential_is_reported_as_revoked_and_not_retried()
    {
        _handler.Enqueue(HttpStatusCode.Unauthorized, Problem(401, "connector.revoked", "the credential was revoked"));

        var error = await Assert.ThrowsAsync<ConnectorApiException>(() => _client.UnpairAsync(CancellationToken.None));

        Assert.True(error.Revoked);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task Pair_sends_no_authorization_header_and_reads_the_credential_from_the_answer()
    {
        _handler.Enqueue(HttpStatusCode.Created,
            """{ "connectorId": "AG1", "poolId": "PL1", "credential": "cvfc_PL1.AG1.new", "apiBaseUrl": "https://api.example.com" }""");
        var paired = await _client.PairAsync(new PairRequest("K7QM-2XRT", new MachineInfo("Desk PC", "windows", "10.0", "x64", "0.1.0")), CancellationToken.None);

        Assert.Equal("AG1", paired.ConnectorId);
        Assert.Equal("<none>", _handler.AuthorizationHeaders.Single());
        Assert.Contains("/connector/v1/pair", _handler.Requests.Single().RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_call_but_pair_sends_the_credential_read_for_each_request()
    {
        _handler.Enqueue(HttpStatusCode.OK, """{ "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "message": null, "kinds": [], "bundles": {} }""");
        await _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None);

        _secrets.Credential = new Secret("cvfc_PL1.AG1.rotated");
        _handler.Enqueue(HttpStatusCode.OK, """{ "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "message": null, "kinds": [], "bundles": {} }""");
        await _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None);

        Assert.Equal($"Connector {Credential}", _handler.AuthorizationHeaders[0]);
        Assert.Equal("Connector cvfc_PL1.AG1.rotated", _handler.AuthorizationHeaders[1]);
    }

    [Fact]
    public async Task A_call_without_a_stored_credential_is_not_sent()
    {
        _secrets.Credential = null;
        await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task A_204_from_the_long_poll_is_null()
    {
        _handler.Enqueue(HttpStatusCode.NoContent, string.Empty);
        var assignment = await _client.NextAssignmentAsync(new OfferRequest([], 1000, 10, 1, ["tracking"], ["tracking.run"]), CancellationToken.None);
        Assert.Null(assignment);
    }

    [Fact]
    public async Task A_problem_json_answer_throws_the_code_and_detail()
    {
        _handler.Enqueue(HttpStatusCode.BadRequest, Problem(400, "connector.pairing_code_invalid", "the code is not valid"));
        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.PairAsync(new PairRequest("XXXX-XXXX", new MachineInfo("m", "windows", "10.0", "x64", "0.1.0")), CancellationToken.None));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("connector.pairing_code_invalid", error.Code);
        Assert.Equal("the code is not valid", error.Message);
    }

    [Fact]
    public async Task An_answer_that_is_not_problem_json_falls_back_to_the_status()
    {
        _handler.Enqueue(HttpStatusCode.InternalServerError, "gateway grumble");
        _handler.Enqueue(HttpStatusCode.InternalServerError, "gateway grumble");
        _handler.Enqueue(HttpStatusCode.InternalServerError, "gateway grumble");
        _handler.Enqueue(HttpStatusCode.InternalServerError, "gateway grumble");
        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None));
        Assert.Equal(500, error.StatusCode);
        Assert.Equal("http.500", error.Code);
    }

    [Fact]
    public async Task A_5xx_is_retried_with_exponential_backoff_and_then_succeeds()
    {
        _handler.Enqueue(HttpStatusCode.BadGateway, Problem(502, "http.502", "x"));
        _handler.Enqueue(HttpStatusCode.BadGateway, Problem(502, "http.502", "x"));
        _handler.Enqueue(HttpStatusCode.OK, """{ "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "message": null, "kinds": [], "bundles": {} }""");

        var answer = await _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None);
        Assert.Equal("0.1.0", answer.MinConnectorVersion);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], _clock.Delays);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task A_5xx_that_keeps_failing_throws_after_the_retries()
    {
        for (var i = 0; i < 4; i++)
        {
            _handler.Enqueue(HttpStatusCode.ServiceUnavailable, Problem(503, "http.503", "down"));
        }

        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(4, _handler.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], _clock.Delays);
    }

    [Fact]
    public async Task A_4xx_is_not_retried()
    {
        _handler.Enqueue(HttpStatusCode.NotFound, Problem(404, "connector.not_found", "no such connector"));
        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None));
        Assert.Equal("connector.not_found", error.Code);
        Assert.Single(_handler.Requests);
        Assert.Empty(_clock.Delays);
    }

    [Fact]
    public async Task A_revoked_answer_is_thrown_at_once()
    {
        _handler.Enqueue(HttpStatusCode.Unauthorized, Problem(401, "connector.revoked", "the credential was revoked"));
        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None));
        Assert.True(error.Revoked);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task An_update_required_answer_is_thrown_at_once()
    {
        _handler.Enqueue((HttpStatusCode)426, Problem(426, "connector.update_required", "update the connector"));
        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.NextAssignmentAsync(new OfferRequest([], 1000, 10, 1, ["tracking"], ["tracking.run"]), CancellationToken.None));
        Assert.True(error.UpdateRequired);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task A_dropped_connection_is_retried_and_then_succeeds()
    {
        _handler.FailuresBeforeSuccess = 2;
        _handler.Enqueue(HttpStatusCode.OK, """{ "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "message": null, "kinds": [], "bundles": {} }""");
        var answer = await _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None);
        Assert.Equal("0.1.0", answer.MinConnectorVersion);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task A_dropped_connection_that_keeps_dropping_throws_unreachable()
    {
        _handler.FailuresBeforeSuccess = 10;
        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None));
        Assert.Equal("http.unreachable", error.Code);
        Assert.Equal(4, _handler.Requests.Count);
    }

    [Fact]
    public async Task The_long_poll_is_not_retried_when_the_connection_drops()
    {
        _handler.FailuresBeforeSuccess = 10;
        await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.NextAssignmentAsync(new OfferRequest([], 1000, 10, 1, ["tracking"], ["tracking.run"]), CancellationToken.None));
        Assert.Single(_handler.Requests);
        Assert.Empty(_clock.Delays);
    }

    [Fact]
    public async Task Release_and_stopped_post_to_their_routes_and_succeed_on_204()
    {
        _handler.Enqueue(HttpStatusCode.NoContent, string.Empty);
        await _client.ReleaseAsync("01J1", new ReleaseRequest(ReleaseReasons.BundleInvalid), CancellationToken.None);
        _handler.Enqueue(HttpStatusCode.NoContent, string.Empty);
        await _client.StoppedAsync("01J1", new StoppedRequest(1, StopReasons.Crashed, "tail"), CancellationToken.None);

        Assert.Contains("/connector/v1/assignments/01J1/release", _handler.Requests[0].RequestUri!.ToString(), StringComparison.Ordinal);
        Assert.Contains("/connector/v1/assignments/01J1/stopped", _handler.Requests[1].RequestUri!.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"bundle_invalid\"", _handler.Bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"logTail\":\"tail\"", _handler.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_client_never_puts_the_credential_in_a_body()
    {
        _handler.Enqueue(HttpStatusCode.OK, """{ "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "message": null, "kinds": [], "bundles": {} }""");
        await _client.HeartbeatAsync(new HeartbeatRequest("0.1.0", "idle", [], null, new Capabilities([], "win-x64", 10, 1, [])), CancellationToken.None);
        Assert.DoesNotContain(Credential, _handler.Bodies.Single(), StringComparison.Ordinal);
    }
}
