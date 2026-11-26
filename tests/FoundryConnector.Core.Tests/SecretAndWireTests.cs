using System.Text.Json;
using FoundryConnector.Api;
using FoundryConnector.Security;

namespace FoundryConnector.Core.Tests;

public class SecretAndWireTests
{
    // An assignment as the API builds it (repos/occiptera-cv-api, foundry_api/compute/assignment.py).
    private const string AssignmentJson = """
    {
      "jobId": "1001", "attemptId": "01J0000000000000000000ABCD", "kind": "tracking.run",
      "runtime": { "type": "bundle", "role": "tracking", "version": "1.0.0", "manifestSha256": "abc", "bundleKey": "bundle-key-value" },
      "gpuUuids": ["GPU-5f1c"],
      "limits": { "maxRuntimeMinutes": 240, "ramMb": 8000, "scratchGb": 20 },
      "env": { "WORKER_MODE": "assigned", "WORKER_API_URL": "https://api.example.com", "FOUNDRY_JOB_ID": "1001",
               "FOUNDRY_ATTEMPT_ID": "01J0000000000000000000ABCD", "FOUNDRY_KIND": "tracking.run", "FOUNDRY_WORKER_ID": "connector:AG1" },
      "runToken": "run-token-value", "scratchGb": 20, "cancelGraceSeconds": 60
    }
    """;

    [Fact]
    public void A_secret_never_shows_its_value_when_printed()
    {
        var secret = new Secret("super-secret");
        Assert.DoesNotContain("super-secret", secret.ToString());
        Assert.DoesNotContain("super-secret", $"{secret}");
        Assert.Equal("super-secret", secret.Reveal());
        Assert.True(new Secret("").IsEmpty && default(Secret).IsEmpty);
    }

    [Fact]
    public void Two_secrets_with_the_same_value_are_equal_and_a_hash_never_depends_on_the_value()
    {
        Assert.Equal(new Secret("a"), new Secret("a"));
        Assert.NotEqual(new Secret("a"), new Secret("b"));
        Assert.Equal(new Secret("a").GetHashCode(), new Secret("b").GetHashCode());
    }

    [Fact]
    public void An_assignment_from_the_api_reads_and_none_of_its_secrets_show_in_its_text()
    {
        var assignment = JsonSerializer.Deserialize<Assignment>(AssignmentJson, Json.Options)!;
        Assert.Equal("tracking.run", assignment.Kind);
        Assert.Equal("tracking", assignment.Runtime.Role);
        Assert.Equal(["GPU-5f1c"], assignment.GpuUuids);
        Assert.Equal(8000, assignment.Limits.RamMb);
        Assert.Equal(60, assignment.CancelGraceSeconds);
        Assert.Equal("connector:AG1", assignment.Env["FOUNDRY_WORKER_ID"]);
        Assert.Equal("run-token-value", assignment.RunToken.Reveal());
        Assert.Equal("bundle-key-value", assignment.Runtime.BundleKey.Reveal());

        var printed = assignment.ToString();
        Assert.DoesNotContain("run-token-value", printed);
        Assert.DoesNotContain("bundle-key-value", printed);
    }

    [Fact]
    public void An_assignment_without_a_cancel_grace_still_reads()
    {
        var withoutGrace = AssignmentJson.Replace(", \"cancelGraceSeconds\": 60", string.Empty, StringComparison.Ordinal);
        Assert.Null(JsonSerializer.Deserialize<Assignment>(withoutGrace, Json.Options)!.CancelGraceSeconds);
    }

    [Fact]
    public void A_pairing_response_keeps_the_credential_a_secret()
    {
        const string body = """{ "connectorId": "AG1", "poolId": "PL1", "credential": "cvfc_PL1.AG1.s3cret", "apiBaseUrl": "https://api.example.com" }""";
        var paired = JsonSerializer.Deserialize<PairResponse>(body, Json.Options)!;
        Assert.Equal("cvfc_PL1.AG1.s3cret", paired.Credential.Reveal());
        Assert.DoesNotContain("s3cret", paired.ToString());
    }

    [Fact]
    public void A_request_is_written_in_camel_case_and_a_heartbeat_response_ignores_fields_it_does_not_know()
    {
        var offer = new OfferRequest([new FreeGpu("GPU-1", 21000)], 40000, 410, 1, ["tracking"], ["tracking.run"]);
        var text = JsonSerializer.Serialize(offer, Json.Options);
        Assert.Contains("\"freeGpus\"", text, StringComparison.Ordinal);
        Assert.Contains("\"freeVramMb\":21000", text, StringComparison.Ordinal);

        const string heartbeat = """
        { "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "message": null,
          "kinds": ["tracking.run"], "bundles": { "tracking": "1.0.0" }, "somethingNew": 1 }
        """;
        var answer = JsonSerializer.Deserialize<HeartbeatResponse>(heartbeat, Json.Options)!;
        Assert.Equal(25, answer.PollSeconds);
        Assert.Equal("1.0.0", answer.Bundles["tracking"]);
        Assert.Null(answer.Message);
    }

    [Theory]
    [InlineData(401, "connector.revoked", true, false)]
    [InlineData(401, "http.401", false, false)]
    [InlineData(426, "connector.update_required", false, true)]
    public void The_api_errors_map_to_what_the_connector_does(int status, string code, bool revoked, bool update)
    {
        var error = new ConnectorApiException(status, code, "x");
        Assert.Equal(revoked, error.Revoked);
        Assert.Equal(update, error.UpdateRequired);
    }
}
