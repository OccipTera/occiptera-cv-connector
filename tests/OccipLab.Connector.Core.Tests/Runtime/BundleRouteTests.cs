using System.Net;
using System.Text;
using OccipLab.Connector.Api;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Http;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>
/// The bundle route (02 section 4) as the client sees it: the same canned-answer handler the API client tests use, so a test can check
/// the route, the query, the credential header and that a link never appears in a body.
/// </summary>
internal sealed class CannedHandler : HttpMessageHandler
{
    public sealed record Answer(HttpStatusCode Status, string Body);

    public Queue<Answer> Answers { get; } = [];

    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> AuthorizationHeaders { get; } = [];

    public void Enqueue(HttpStatusCode status, string body) => Answers.Enqueue(new Answer(status, body));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        AuthorizationHeaders.Add(request.Headers.Authorization?.ToString() ?? "<none>");
        if (Answers.Count == 0)
        {
            throw new InvalidOperationException("the fake handler has no answer queued");
        }

        var canned = Answers.Dequeue();
        return Task.FromResult(new HttpResponseMessage(canned.Status)
        {
            Content = new StringContent(canned.Body, Encoding.UTF8, "application/json"),
        });
    }
}

public class BundleRouteTests : IDisposable
{
    private const string Credential = "cvfc_PL1.AG1.credential-value";

    private readonly CannedHandler _handler = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly ConnectorApiClient _client;

    public BundleRouteTests()
    {
        _secrets.Credential = new Secret(Credential);
        _client = new ConnectorApiClient(new Uri("https://api.example.com/"), new HttpClient(_handler), _secrets, new FakeClock { AutoAdvance = true });
    }

    public void Dispose()
    {
        _handler.Dispose();
        GC.SuppressFinalize(this);
    }

    private const string LinksBody = """
        { "role": "tracking", "version": "1.2.0", "platform": "win-x64", "manifestSha256": "aa11",
          "manifest": { "url": "https://blob.example.com/m.json?sig=abc" },
          "signature": { "url": "https://blob.example.com/m.sig?sig=def" },
          "layers": [ { "name": "base", "kind": "base", "sha256": "bb22", "sizeBytes": 100, "url": "https://blob.example.com/base?sig=ghi" } ],
          "expiresAt": "2026-11-26T12:30:00Z" }
        """;

    [Fact]
    public async Task GetBundle_gets_the_role_route_with_the_platform_query_and_the_credential()
    {
        _handler.Enqueue(HttpStatusCode.OK, LinksBody);
        var links = await _client.GetBundleAsync("tracking", "win-x64", CancellationToken.None);

        Assert.NotNull(links);
        Assert.Equal("tracking", links!.Role);
        Assert.Equal("1.2.0", links.Version);
        Assert.Equal("aa11", links.ManifestSha256);
        Assert.Equal("https://blob.example.com/m.json?sig=abc", links.Manifest.Url);
        Assert.Equal("https://blob.example.com/m.sig?sig=def", links.Signature.Url);
        Assert.Equal("https://blob.example.com/base?sig=ghi", links.Layers.Single().Url);
        Assert.Equal(100, links.Layers.Single().SizeBytes);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 12, 30, 0, TimeSpan.Zero), links.ExpiresAt);

        var request = _handler.Requests.Single();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.example.com/connector/v1/bundles/tracking?platform=win-x64", request.RequestUri!.ToString());
        Assert.Equal($"Connector {Credential}", _handler.AuthorizationHeaders.Single());
        // The signed links come back in the answer; they never go out in a request.
        Assert.Null(request.Content);
    }

    [Fact]
    public async Task A_404_from_the_bundle_route_is_no_bundle_published()
    {
        _handler.Enqueue(HttpStatusCode.NotFound, """{ "status": 404, "code": "bundle.not_published", "detail": "none" }""");
        var links = await _client.GetBundleAsync("training", "linux-x64", CancellationToken.None);
        Assert.Null(links);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task A_503_from_the_bundle_route_is_retried_and_then_answered()
    {
        _handler.Enqueue(HttpStatusCode.ServiceUnavailable, """{ "status": 503, "code": "store.unavailable", "detail": "down" }""");
        _handler.Enqueue(HttpStatusCode.OK, LinksBody);
        var links = await _client.GetBundleAsync("tracking", "win-x64", CancellationToken.None);
        Assert.NotNull(links);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task A_revoked_answer_on_the_bundle_route_throws_at_once()
    {
        _handler.Enqueue(HttpStatusCode.Unauthorized, """{ "status": 401, "code": "connector.revoked", "detail": "revoked" }""");
        var error = await Assert.ThrowsAsync<ConnectorApiException>(
            () => _client.GetBundleAsync("tracking", "win-x64", CancellationToken.None));
        Assert.True(error.Revoked);
        Assert.Single(_handler.Requests);
    }
}
