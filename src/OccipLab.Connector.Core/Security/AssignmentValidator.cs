using System.Text.RegularExpressions;
using OccipLab.Connector.Api;
using OccipLab.Connector.Bundles;

namespace OccipLab.Connector.Security;

/// <summary>What the connector knows when an assignment arrives, to check it against.</summary>
public sealed record ValidationContext(
    IReadOnlySet<string> RunnableRoles,
    IReadOnlySet<string> AcceptedKinds,
    IReadOnlySet<string> FreeGpuUuids,
    IReadOnlyDictionary<string, string> ExpectedBundleVersions,
    Uri ApiBaseUrl,
    bool Development);

/// <summary>The outcome: fine, or the release reason (02 section 5) and a sentence for the log. The detail never holds a secret.</summary>
public sealed record ValidationResult(bool Ok, string? ReleaseReason, string Detail)
{
    public static readonly ValidationResult Valid = new(true, null, "ok");

    public static ValidationResult Refuse(string releaseReason, string detail) => new(false, releaseReason, detail);
}

public interface IAssignmentValidator
{
    ValidationResult Validate(Assignment assignment, ValidationContext context);
}

/// <summary>
/// The connector never does what the server says without checking it first (06 section 1: the connector runs only a signed runtime it can name by role
/// and version). An assignment that fails any check is released, not run: unknown runtime, a bundle older than the server last asked for,
/// an environment key outside the fixed allowlist, a GPU the connector did not offer, an id that is not safe as a folder name.
/// </summary>
public sealed partial class AssignmentValidator : IAssignmentValidator
{
    /// <summary>The only names the server may send in <c>env</c>. The same list for every workload; a new workload never adds one (04 section 4).</summary>
    public static readonly IReadOnlySet<string> EnvAllowlist = new HashSet<string>(StringComparer.Ordinal)
    {
        "WORKER_MODE", "WORKER_API_URL", "OCCIPLAB_JOB_ID", "OCCIPLAB_ATTEMPT_ID", "OCCIPLAB_KIND", "OCCIPLAB_WORKER_ID",
    };

    private const int MaxEnvValueLength = 2048;

    // Ids become folder names under the data folder: letters, digits, dash and underscore only, never a path.
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex SafeId();

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,31}$")]
    private static partial Regex SafeRole();

    [GeneratedRegex("^[0-9]+(\\.[0-9]+){0,3}$")]
    private static partial Regex DottedVersion();

    [GeneratedRegex("^[a-f0-9]{64}$")]
    private static partial Regex Sha256Hex();

    public ValidationResult Validate(Assignment assignment, ValidationContext context)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(context);

        if (!SafeId().IsMatch(assignment.JobId) || !SafeId().IsMatch(assignment.AttemptId))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the assignment's ids are not safe to use as folder names");
        }

        if (assignment.RunToken.IsEmpty)
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the assignment carries no run token");
        }

        if (!context.AcceptedKinds.Contains(assignment.Kind))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the assignment's kind is not one this machine accepts");
        }

        var runtime = assignment.Runtime;
        if (!string.Equals(runtime.Type, "bundle", StringComparison.Ordinal))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the assignment names a runtime type this connector does not run");
        }

        if (!SafeRole().IsMatch(runtime.Role) || !context.RunnableRoles.Contains(runtime.Role))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the assignment names a runtime role this machine cannot run");
        }

        var bundle = ValidateBundleFields(runtime, context);
        if (bundle is not null)
        {
            return bundle;
        }

        var gpus = ValidateGpus(assignment, context);
        if (gpus is not null)
        {
            return gpus;
        }

        if (assignment.Limits.MaxRuntimeMinutes <= 0 || assignment.Limits.RamMb <= 0 || assignment.Limits.ScratchGb <= 0)
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the assignment's limits are not positive");
        }

        return ValidateEnvironment(assignment, context) ?? ValidationResult.Valid;
    }

    private static ValidationResult? ValidateBundleFields(RuntimeSpec runtime, ValidationContext context)
    {
        if (!DottedVersion().IsMatch(runtime.Version))
        {
            return ValidationResult.Refuse(ReleaseReasons.BundleInvalid, "the bundle version is not a dotted number");
        }

        if (!Sha256Hex().IsMatch(runtime.ManifestSha256))
        {
            return ValidationResult.Refuse(ReleaseReasons.BundleInvalid, "the manifest digest is not a SHA-256");
        }

        // A bundle older than the one the server last asked for is refused (06 section 4, rule 1): a downgrade is how an old, vulnerable
        // bundle would be put back in use.
        if (context.ExpectedBundleVersions.TryGetValue(runtime.Role, out var expected)
            && ManifestVersion.Compare(runtime.Version, expected) < 0)
        {
            return ValidationResult.Refuse(ReleaseReasons.BundleInvalid, "the bundle is older than the version the server asked for");
        }

        return null;
    }

    private static ValidationResult? ValidateGpus(Assignment assignment, ValidationContext context)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uuid in assignment.GpuUuids)
        {
            if (!context.FreeGpuUuids.Contains(uuid) || !seen.Add(uuid))
            {
                return ValidationResult.Refuse(ReleaseReasons.GpuUnavailable, "the assignment names a GPU that was not offered or is repeated");
            }
        }

        return null;
    }

    private static ValidationResult? ValidateEnvironment(Assignment assignment, ValidationContext context)
    {
        foreach (var (key, value) in assignment.Env)
        {
            if (!EnvAllowlist.Contains(key))
            {
                return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the assignment sets an environment name outside the allowlist");
            }

            if (value.Length > MaxEnvValueLength || value.Any(char.IsControl))
            {
                return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "an environment value is too long or holds control characters");
            }
        }

        var env = assignment.Env;
        if (!env.TryGetValue("WORKER_MODE", out var mode) || !string.Equals(mode, "assigned", StringComparison.Ordinal))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the worker mode must be assigned");
        }

        // The environment must describe this assignment and no other.
        if (!Matches(env, "OCCIPLAB_JOB_ID", assignment.JobId) || !Matches(env, "OCCIPLAB_ATTEMPT_ID", assignment.AttemptId)
            || !Matches(env, "OCCIPLAB_KIND", assignment.Kind))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the environment does not match the assignment");
        }

        if (!env.TryGetValue("OCCIPLAB_WORKER_ID", out var worker) || !worker.StartsWith("connector:", StringComparison.Ordinal))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the worker id is not a connector id");
        }

        // The worker presents its run token to this address, so it must be the API the connector was paired with, over TLS.
        if (!env.TryGetValue("WORKER_API_URL", out var url) || !Uri.TryCreate(url, UriKind.Absolute, out var api)
            || !SameApi(api, context.ApiBaseUrl, context.Development))
        {
            return ValidationResult.Refuse(ReleaseReasons.RuntimeUnavailable, "the worker API address is not the API this machine is paired with");
        }

        return null;
    }

    private static bool Matches(IReadOnlyDictionary<string, string> env, string key, string expected) =>
        env.TryGetValue(key, out var value) && string.Equals(value, expected, StringComparison.Ordinal);

    private static bool SameApi(Uri candidate, Uri paired, bool development)
    {
        if (!string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) && !development)
        {
            return false;
        }

        return string.Equals(candidate.Host, paired.Host, StringComparison.OrdinalIgnoreCase) && candidate.Port == paired.Port;
    }
}
