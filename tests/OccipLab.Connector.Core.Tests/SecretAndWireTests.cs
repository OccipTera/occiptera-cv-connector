using System.Text.Json;
using OccipLab.Connector.Api;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests;

public class SecretAndWireTests
{
    // An assignment as the API builds it (repos/occiptera-cv-api, occiplab_api/compute/assignment.py).
    private const string AssignmentJson = """
    {
      "jobId": "1001", "attemptId": "01J0000000000000000000ABCD", "kind": "tracking.run",
      "runtime": { "type": "bundle", "role": "tracking", "version": "1.0.0", "manifestSha256": "abc", "bundleKey": "bundle-key-value" },
      "gpuUuids": ["GPU-5f1c"],
      "limits": { "maxRuntimeMinutes": 240, "ramMb": 8000, "scratchGb": 20 },
      "env": { "WORKER_MODE": "assigned", "WORKER_API_URL": "https://api.example.com", "OCCIPLAB_JOB_ID": "1001",
               "OCCIPLAB_ATTEMPT_ID": "01J0000000000000000000ABCD", "OCCIPLAB_KIND": "tracking.run", "OCCIPLAB_WORKER_ID": "connector:AG1" },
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
        Assert.Equal("connector:AG1", assignment.Env["OCCIPLAB_WORKER_ID"]);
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

    [Fact]
    public void A_heartbeat_answer_names_the_runs_and_one_from_an_older_api_has_none()
    {
        const string withRuns = """
        { "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "message": null,
          "kinds": ["tracking.run"], "bundles": { "tracking": "1.0.0" },
          "runs": [ { "attemptId": "01J0000000000000000000ABCD", "kind": "tracking.run", "jobName": "Hive entrance", "percent": 62.5,
                      "stage": "tracking", "currentFrame": 1250, "totalFrames": 2000, "somethingNew": true },
                    { "attemptId": "01J0000000000000000000FGHI", "kind": "tracking.run", "jobName": null } ] }
        """;
        var answer = JsonSerializer.Deserialize<HeartbeatResponse>(withRuns, Json.Options)!;
        Assert.Equal(2, answer.Runs!.Count);
        Assert.Equal(new RunInfo("01J0000000000000000000ABCD", "tracking.run", "Hive entrance", 62.5, "tracking", 1250, 2000), answer.Runs[0]);
        Assert.Null(answer.Runs[1].JobName);
        Assert.Null(answer.Runs[1].Percent);

        const string older = """{ "minConnectorVersion": "0.1.0", "pollSeconds": 25, "heartbeatSeconds": 30, "revoked": false, "kinds": [], "bundles": {} }""";
        Assert.Null(JsonSerializer.Deserialize<HeartbeatResponse>(older, Json.Options)!.Runs);
    }

    [Fact]
    public void A_gpu_is_marked_disabled_in_the_heartbeat_only_when_it_is()
    {
        var on = new GpuInfo(0, "GPU-1", "NVIDIA Test", 24576, 20000, "8.6", "581.15");
        Assert.DoesNotContain("disabled", JsonSerializer.Serialize(on, Json.Options), StringComparison.Ordinal);
        Assert.Contains("\"disabled\":true", JsonSerializer.Serialize(on with { Disabled = true }, Json.Options), StringComparison.Ordinal);
    }

    private static StatusDto FullStatus()
    {
        var name = new string('N', 80);
        var gpus = Enumerable.Range(0, 16)
            .Select(i => new GpuStatus(name, 24576, 20000, "581.15.0.0", $"GPU-5f1c2b3a-0000-4000-8000-{i:D12}", i % 2 == 0, "tracking.run"))
            .ToList();
        var runs = Enumerable.Range(0, 8)
            .Select(i => new RunStatus($"01J000000000000000000{i:D5}", "tracking.run", name, 62.5, new string('s', 64), 1250, 2000, RunPhase.Running, DateTimeOffset.UnixEpoch))
            .ToList();
        var runtimes = Enumerable.Range(0, 8)
            .Select(i => new RuntimeStatus($"role-{i}", "1.0.0", RuntimePhase.Downloading, 3_100_000_000, 3_100_000_000, 0, 50_000_000, "tracking.run", new string('p', 120)))
            .ToList();
        return new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, true, DateTimeOffset.UnixEpoch, gpus,
            new CurrentRunStatus(name, "tracking.run", 62.5), new PreparingStatus("tracking", "1.0.0", 10, 20), new string('a', 200), "0.1.0",
            "https://app.example.com/", runs, runtimes);
    }

    [Fact]
    public void A_full_status_stays_under_the_pipes_line_and_holds_no_credential_token_key_link_or_run_folder()
    {
        var text = JsonSerializer.Serialize(FullStatus(), PipeJson.Options);

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) < PipeJson.MaxLineBytes, $"the status is {text.Length} bytes");
        foreach (var word in new[] { "credential", "token", "secret", "password", "bundleKey", "cvfc_", "sig=", "runToken", "\\\\runs\\\\", "/runs/" })
        {
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
        }

        // The wire names the window reads.
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        Assert.Equal(8, root.GetProperty("runs").GetArrayLength());
        Assert.Equal("running", root.GetProperty("runs")[0].GetProperty("phase").GetString());
        Assert.Equal("downloading", root.GetProperty("runtimes")[0].GetProperty("phase").GetString());
        Assert.Equal(16, root.GetProperty("gpus").GetArrayLength());
        Assert.False(root.GetProperty("gpus")[1].GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void A_status_from_a_service_without_the_new_fields_still_reads()
    {
        const string old = """
        { "state": "idle", "machineName": "Desk PC", "accountName": null, "paired": true, "paused": false, "pausedUntil": null,
          "gpus": [ { "name": "GeForce RTX 3090", "vramMb": 24576, "freeVramMb": 21000 } ], "currentRun": null, "preparing": null,
          "attention": null, "connectorVersion": "0.1.0" }
        """;
        var status = JsonSerializer.Deserialize<StatusDto>(old, PipeJson.Options)!;
        Assert.Null(status.Runs);
        Assert.Null(status.Runtimes);
        Assert.True(status.Gpus[0].Enabled);
        Assert.Null(status.Gpus[0].Uuid);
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
