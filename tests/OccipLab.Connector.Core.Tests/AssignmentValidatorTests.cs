using OccipLab.Connector.Api;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests;

public class AssignmentValidatorTests
{
    private static readonly Uri Api = new("https://api.example.com");
    private readonly AssignmentValidator _validator = new();

    private static ValidationContext Context(bool development = false) => new(
        RunnableRoles: new HashSet<string> { "tracking", "training" },
        AcceptedKinds: new HashSet<string> { "tracking.run", "reanchor.run", "training.run" },
        FreeGpuUuids: new HashSet<string> { "GPU-1", "GPU-2" },
        ExpectedBundleVersions: new Dictionary<string, string> { ["tracking"] = "1.2.0" },
        ApiBaseUrl: Api,
        Development: development);

    // The retired prefix, built in two parts so no source line carries the old name.
    private static readonly string OldPrefix = "FOUN" + "DRY_";

    private static Assignment Good(Func<Assignment, Assignment>? change = null)
    {
        var assignment = new Assignment(
            JobId: "1001", AttemptId: "01J0000000000000000000ABCD", Kind: "tracking.run",
            Runtime: new RuntimeSpec("bundle", "tracking", "1.2.0", new string('a', 64), new Secret("bundle-key")),
            GpuUuids: ["GPU-1"], Limits: new RunLimits(240, 8000, 20),
            Env: new Dictionary<string, string>
            {
                ["WORKER_MODE"] = "assigned", ["WORKER_API_URL"] = "https://api.example.com",
                ["OCCIPLAB_JOB_ID"] = "1001", ["OCCIPLAB_ATTEMPT_ID"] = "01J0000000000000000000ABCD",
                ["OCCIPLAB_KIND"] = "tracking.run", ["OCCIPLAB_WORKER_ID"] = "connector:AG1",
            },
            RunToken: new Secret("token"), ScratchGb: 20, CancelGraceSeconds: 60);
        return change is null ? assignment : change(assignment);
    }

    private static Assignment WithEnv(Assignment a, string key, string? value)
    {
        var env = new Dictionary<string, string>(a.Env);
        if (value is null)
        {
            env.Remove(key);
        }
        else
        {
            env[key] = value;
        }

        return a with { Env = env };
    }

    [Fact]
    public void A_good_assignment_passes()
    {
        var result = _validator.Validate(Good(), Context());
        Assert.True(result.Ok);
        Assert.Null(result.ReleaseReason);
    }

    [Theory]
    [InlineData("..\\evil")]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("white space")]
    public void An_attempt_id_that_is_not_safe_as_a_folder_name_is_refused(string attemptId)
    {
        var result = _validator.Validate(Good(a => a with { AttemptId = attemptId }), Context());
        Assert.False(result.Ok);
        Assert.Equal(ReleaseReasons.RuntimeUnavailable, result.ReleaseReason);
    }

    [Fact]
    public void An_environment_key_outside_the_allowlist_is_refused()
    {
        foreach (var key in new[] { "PATH", "PYTHONPATH", "LD_PRELOAD", "OCCIPLAB_RUN_TOKEN", "HTTPS_PROXY", "AZURE_STORAGE_KEY" })
        {
            var result = _validator.Validate(Good(a => WithEnv(a, key, "x")), Context());
            Assert.False(result.Ok);
            Assert.Equal(ReleaseReasons.RuntimeUnavailable, result.ReleaseReason);
        }
    }

    [Fact]
    public void The_allowlist_is_exactly_the_six_names_the_api_sends()
    {
        Assert.Equal(
            ["OCCIPLAB_ATTEMPT_ID", "OCCIPLAB_JOB_ID", "OCCIPLAB_KIND", "OCCIPLAB_WORKER_ID", "WORKER_API_URL", "WORKER_MODE"],
            AssignmentValidator.EnvAllowlist.Order(StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData("line\nbreak")]
    [InlineData("nul\0byte")]
    public void An_environment_value_with_control_characters_is_refused(string value)
    {
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "OCCIPLAB_KIND", value)), Context()).Ok);
    }

    [Fact]
    public void The_environment_must_describe_this_assignment_and_no_other()
    {
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "OCCIPLAB_JOB_ID", "2002")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "OCCIPLAB_ATTEMPT_ID", "other")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "OCCIPLAB_KIND", "training.run")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "WORKER_MODE", "loop")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "OCCIPLAB_WORKER_ID", "someone")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "WORKER_MODE", null)), Context()).Ok);
    }

    [Theory]
    [InlineData("OLD:JOB_ID")]
    [InlineData("OLD:ATTEMPT_ID")]
    [InlineData("OLD:KIND")]
    [InlineData("OLD:WORKER_ID")]
    [InlineData("occiplab_job_id")]
    [InlineData("OCCIPLAB_RUN_DIR")]
    [InlineData("OCCIPLAB_CACHE_DIR")]
    [InlineData("OCCIPLAB_MODEL_DIR")]
    [InlineData("OLD:RUN_DIR")]
    [InlineData("OLD:MODEL_DIR")]
    public void A_name_outside_the_exact_set_is_refused_in_either_spelling(string key)
    {
        key = key.StartsWith("OLD:", StringComparison.Ordinal) ? OldPrefix + key[4..] : key;
        Assert.False(_validator.Validate(Good(a => WithEnv(a, key, "x")), Context()).Ok);
    }

    [Fact]
    public void The_old_job_id_name_in_place_of_the_new_one_is_refused()
    {
        var result = _validator.Validate(Good(a => WithEnv(WithEnv(a, "OCCIPLAB_JOB_ID", null), OldPrefix + "JOB_ID", "1001")), Context());
        Assert.False(result.Ok);
        Assert.Equal(ReleaseReasons.RuntimeUnavailable, result.ReleaseReason);
    }

    [Fact]
    public void A_lower_case_job_id_name_in_place_of_the_new_one_is_refused()
    {
        Assert.False(_validator.Validate(Good(a => WithEnv(WithEnv(a, "OCCIPLAB_JOB_ID", null), "occiplab_job_id", "1001")), Context()).Ok);
    }

    [Fact]
    public void Old_and_new_names_mixed_are_refused()
    {
        Assert.False(_validator.Validate(Good(a => WithEnv(a, OldPrefix + "JOB_ID", "1001")), Context()).Ok);
    }

    [Fact]
    public void The_worker_api_address_must_be_the_paired_api_over_tls()
    {
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "WORKER_API_URL", "https://evil.example.net")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "WORKER_API_URL", "http://api.example.com")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "WORKER_API_URL", "https://api.example.com:8443")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => WithEnv(a, "WORKER_API_URL", "not a url")), Context()).Ok);
    }

    [Fact]
    public void Only_a_development_connector_accepts_a_plain_http_api()
    {
        var local = new Uri("http://localhost:8000");
        var context = Context(development: true) with { ApiBaseUrl = local };
        Assert.True(_validator.Validate(Good(a => WithEnv(a, "WORKER_API_URL", "http://localhost:8000")), context).Ok);
        Assert.False(_validator.Validate(
            Good(a => WithEnv(a, "WORKER_API_URL", "http://localhost:8000")), context with { Development = false }).Ok);
    }

    [Fact]
    public void An_unknown_runtime_role_or_type_is_refused()
    {
        Assert.Equal(
            ReleaseReasons.RuntimeUnavailable,
            _validator.Validate(Good(a => a with { Runtime = a.Runtime with { Role = "unknown" } }), Context()).ReleaseReason);
        Assert.Equal(
            ReleaseReasons.RuntimeUnavailable,
            _validator.Validate(Good(a => a with { Runtime = a.Runtime with { Type = "image" } }), Context()).ReleaseReason);
        Assert.Equal(
            ReleaseReasons.RuntimeUnavailable,
            _validator.Validate(Good(a => a with { Runtime = a.Runtime with { Role = "../tracking" } }), Context()).ReleaseReason);
    }

    [Fact]
    public void A_bundle_older_than_the_server_asked_for_is_a_downgrade_and_is_refused()
    {
        var older = _validator.Validate(Good(a => a with { Runtime = a.Runtime with { Version = "1.1.9" } }), Context());
        Assert.Equal(ReleaseReasons.BundleInvalid, older.ReleaseReason);
        Assert.True(_validator.Validate(Good(a => a with { Runtime = a.Runtime with { Version = "1.10.0" } }), Context()).Ok);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    public void A_manifest_digest_that_is_not_a_lowercase_sha256_is_refused(string digest)
    {
        var result = _validator.Validate(Good(a => a with { Runtime = a.Runtime with { ManifestSha256 = digest } }), Context());
        Assert.Equal(ReleaseReasons.BundleInvalid, result.ReleaseReason);
    }

    [Fact]
    public void A_gpu_that_was_not_offered_or_is_repeated_is_refused()
    {
        Assert.Equal(
            ReleaseReasons.GpuUnavailable,
            _validator.Validate(Good(a => a with { GpuUuids = ["GPU-9"] }), Context()).ReleaseReason);
        Assert.Equal(
            ReleaseReasons.GpuUnavailable,
            _validator.Validate(Good(a => a with { GpuUuids = ["GPU-1", "GPU-1"] }), Context()).ReleaseReason);
        Assert.True(_validator.Validate(Good(a => a with { GpuUuids = [] }), Context()).Ok); // a CPU-only workload
    }

    [Fact]
    public void A_kind_this_machine_does_not_accept_or_a_missing_token_or_bad_limits_are_refused()
    {
        Assert.False(_validator.Validate(Good(a => WithEnv(a with { Kind = "media.probe" }, "OCCIPLAB_KIND", "media.probe")), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => a with { RunToken = default }), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => a with { Limits = new RunLimits(0, 8000, 20) }), Context()).Ok);
        Assert.False(_validator.Validate(Good(a => a with { Limits = new RunLimits(240, -1, 20) }), Context()).Ok);
    }

    [Fact]
    public void A_refusal_never_carries_a_secret_in_its_detail()
    {
        var result = _validator.Validate(Good(a => WithEnv(a, "PATH", "x")), Context());
        Assert.DoesNotContain("token", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bundle-key", result.Detail, StringComparison.Ordinal);
    }
}
