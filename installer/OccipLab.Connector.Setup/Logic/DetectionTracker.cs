using OccipLab.Connector.Presentation.Setup;

namespace OccipLab.Connector.Setup;

/// <summary>
/// What the engine's detect phase tells the bootstrapper, gathered into the view model's <see cref="SetupStart"/>: an older or newer bundle or MSI of this
/// product (related products), and whether this very package is already installed (the same version, so the maintenance page).
/// </summary>
internal sealed class DetectionTracker(string thisVersion)
{
    private string? _older;
    private string? _newer;
    private bool _same;
    private bool _removedByUpgrade;

    public string ThisVersion => thisVersion;

    /// <summary>A related bundle or MSI of this product is installed at <paramref name="version"/> (older, equal or newer than this setup).</summary>
    public void RelatedVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return;
        }

        var order = SetupVersion.Compare(version, thisVersion);
        if (order is null)
        {
            return;
        }

        if (order < 0)
        {
            _older = Highest(_older, version);
        }
        else if (order > 0)
        {
            _newer = Highest(_newer, version);
        }
        else
        {
            _same = true;
        }
    }

    /// <summary>This setup's own MSI is installed (the engine's package state is Present).</summary>
    public void PackagePresent() => _same = true;

    /// <summary>
    /// A newer setup is replacing this one (the engine runs this older bundle with the upgrade relation to remove it): the newer version it finds is the one
    /// doing the replacing, not a reason to refuse, so it is not reported as "a newer version is installed".
    /// </summary>
    public void RemovedByUpgrade() => _removedByUpgrade = true;

    public SetupStart Build(SetupMode mode, string defaultFolder)
    {
        var newer = _newer is not null && !_removedByUpgrade;
        var installed = newer ? _newer : _same ? thisVersion : _older;
        return new SetupStart(
            installed,
            thisVersion,
            newer,
            mode.Request == SetupRequest.Uninstall,
            mode.Request == SetupRequest.Repair,
            defaultFolder);
    }

    private static string Highest(string? current, string candidate) =>
        current is null || SetupVersion.Compare(candidate, current) > 0 ? candidate : current;
}

/// <summary>Version order for the versions the engine and the MSI report: numbers like 0.4.0, optionally with a suffix (0.4.0-dev), which does not count.</summary>
internal static class SetupVersion
{
    /// <summary>Negative when <paramref name="left"/> is older, positive when newer, 0 when equal; null when either is not a version.</summary>
    public static int? Compare(string left, string right)
    {
        var a = Parse(left);
        var b = Parse(right);
        return a is null || b is null ? null : a.CompareTo(b);
    }

    private static Version? Parse(string text)
    {
        var core = text.Trim();
        var cut = core.IndexOfAny(['-', '+']);
        if (cut >= 0)
        {
            core = core[..cut];
        }

        if (!Version.TryParse(core, out var version))
        {
            return null;
        }

        // 1.2 and 1.2.0 are the same version; Version.CompareTo treats a missing part as lower.
        return new Version(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));
    }
}
