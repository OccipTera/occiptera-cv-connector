using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Tray;

/// <summary>
/// One row of the checks window: the check's name, whether it passed, and its fix in words when it did not (the mock-up's
/// "Run checks" window).
/// </summary>
public sealed record CheckRow(string Name, bool Passed, string? Fix);

/// <summary>
/// The checks window's state (04 section 2a, the mock-up's Checks window): the passed count and one row per check, each with its
/// fix when it failed. Pure, so it is unit-tested without a desktop.
/// </summary>
public sealed class ChecksViewModel
{
    public string Heading { get; }

    /// <summary>The machine line under the heading, in words.</summary>
    public string MachineLine { get; }

    public IReadOnlyList<CheckRow> Rows { get; }

    /// <summary>True when every check passed.</summary>
    public bool AllPassed { get; }

    public ChecksViewModel(string machineName, string connectorVersion, IReadOnlyList<CheckResult> checks)
    {
        Rows = checks.Select(c => new CheckRow(c.Name, c.Passed, c.Fix)).ToList();
        var passed = Rows.Count(r => r.Passed);
        Heading = passed == Rows.Count
            ? "All checks passed"
            : $"{passed} of {Rows.Count} checks passed";
        MachineLine = $"{machineName} - connector {connectorVersion}";
        AllPassed = passed == Rows.Count;
    }
}
