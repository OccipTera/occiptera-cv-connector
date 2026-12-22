using System.Text.RegularExpressions;

namespace OccipLab.Connector.Cli;

/// <summary>
/// A pairing code as the user types it (Q35): 8 characters, the dash optional, case-insensitive. It is normalised to 8 uppercase
/// characters and then checked, so <c>ab-cd-ef-12</c> and <c>ABCDEF12</c> are the same code.
/// </summary>
public static partial class PairCode
{
    [GeneratedRegex("^[A-Z0-9]{8}$")]
    private static partial Regex Valid();

    /// <summary>The normalised code, or a <see cref="UsageException"/> naming what is wrong with it.</summary>
    public static string Normalize(string code)
    {
        var stripped = code.Replace("-", string.Empty, StringComparison.Ordinal);
        if (stripped.Length != 8)
        {
            throw new UsageException("the pairing code is 8 characters, the dash optional");
        }

        if (!stripped.All(c => char.IsLetterOrDigit(c)))
        {
            throw new UsageException("the pairing code holds letters and numbers only");
        }

        var upper = stripped.ToUpperInvariant();
        return Valid().IsMatch(upper)
            ? upper
            : throw new UsageException("the pairing code holds letters and numbers only");
    }
}
