using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Tray;

/// <summary>
/// The pairing code as the user types it in the first-run window: 8 characters, the dash optional, case-insensitive, spaces
/// ignored. It is normalised to 8 uppercase characters, so <c>ab-cd-ef-12</c>, <c>abcdef12</c> and <c>AB CD EF 12</c> are the same
/// code.
/// </summary>
public static class PairingCode
{
    /// <summary>The normalised code, or null when the typed text is not a code.</summary>
    public static string? Normalize(string typed)
    {
        var stripped = typed.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal);
        if (stripped.Length != 8 || !stripped.All(char.IsLetterOrDigit))
        {
            return null;
        }

        return stripped.ToUpperInvariant();
    }
}

/// <summary>
/// The first-run window's state (04 section 2a): what the window shows and what it may do, in words, for each moment. Pure, so
/// every state is unit-tested without a desktop.
/// </summary>
public sealed class PairingViewModel
{
    public enum Phase
    {
        Enter,
        Pairing,
        Paired,
        Problem,
    }

    public Phase Stage { get; }

    /// <summary>The window's heading, in words.</summary>
    public string Heading { get; }

    /// <summary>The problem's fix, in words, when <see cref="Stage"/> is <see cref="Phase.Problem"/>.</summary>
    public string? ProblemMessage { get; }

    /// <summary>The link the problem points at (the driver download, the proxy setting), when it has one.</summary>
    public string? ProblemLinkText { get; }

    /// <summary>The probed GPU, shown before anything is sent, when the probe found one.</summary>
    public string? GpuLine { get; }

    /// <summary>The machine name the window will pair with; the user may change it.</summary>
    public string MachineName { get; }

    /// <summary>The code the user typed, normalised; null while the field is not a code yet.</summary>
    public string? NormalisedCode { get; }

    /// <summary>The name the account is paired as, when <see cref="Phase"/> is <see cref="Phase.Paired"/>.</summary>
    public string? PairedAs { get; }

    /// <summary>The primary button's words.</summary>
    public string PrimaryButtonText { get; }

    /// <summary>The secondary button's words.</summary>
    public string SecondaryButtonText { get; }

    /// <summary>Whether the primary button is enabled.</summary>
    public bool PrimaryEnabled { get; }

    private PairingViewModel(
        Phase phase, string heading, string? problemMessage, string? problemLinkText, string? gpuLine,
        string machineName, string? normalisedCode, string? pairedAs,
        string primaryButtonText, string secondaryButtonText, bool primaryEnabled)
    {
        Stage = phase;
        Heading = heading;
        ProblemMessage = problemMessage;
        ProblemLinkText = problemLinkText;
        GpuLine = gpuLine;
        MachineName = machineName;
        NormalisedCode = normalisedCode;
        PairedAs = pairedAs;
        PrimaryButtonText = primaryButtonText;
        SecondaryButtonText = secondaryButtonText;
        PrimaryEnabled = primaryEnabled;
    }

    /// <summary>The window while the user is entering the code.</summary>
    public static PairingViewModel Enter(string machineName, string codeTyped, IReadOnlyList<GpuStatus> gpus)
    {
        var gpu = GpuLineOf(gpus);
        return new PairingViewModel(
            Phase.Enter,
            "Pair this computer",
            null, null, gpu,
            machineName,
            PairingCode.Normalize(codeTyped),
            null,
            "Pair", "Cancel",
            PairingCode.Normalize(codeTyped) is not null);
    }

    /// <summary>The window while the pairing is going.</summary>
    public static PairingViewModel Pairing(string machineName) => new(
        Phase.Pairing,
        "Pairing…",
        null, null, null,
        machineName, null, null,
        "Pair", "Cancel",
        false);

    /// <summary>The window after a successful pairing.</summary>
    public static PairingViewModel Paired(string pairedAs, IReadOnlyList<GpuStatus> gpus)
    {
        var gpu = gpus.Count == 0 ? null : string.Join(", ", gpus.Select(g => $"{g.Name} - {g.VramMb / 1024} GB"));
        return new PairingViewModel(
            Phase.Paired,
            $"Paired as {pairedAs}",
            null, null, gpu,
            pairedAs, null, pairedAs,
            "Open OccipLab", "Close",
            true);
    }

    /// <summary>
    /// The window after a failed pairing: the problems of 04 section 2a, each in words with its fix. A wrong or expired code is
    /// one message (02 section 3): the tray cannot tell which, and neither does the server.
    /// </summary>
    public static PairingViewModel Problem(string machineName, string codeTyped, string problem, string? linkText = null) => new(
        Phase.Problem,
        "Pairing did not work",
        problem, linkText, null,
        machineName,
        PairingCode.Normalize(codeTyped),
        null,
        "Try again", "Cancel",
        true);

    /// <summary>The problems the window knows, in words, with their fixes (04 section 2a).</summary>
    public static class Problems
    {
        public const string WrongOrExpiredCode =
            "That code did not work. It may have expired or been used already: make a new one in the web app.";
        public const string NoGpu =
            "This computer has no NVIDIA GPU. Tracking and training need one; the machine can pair, but it will not get work.";
        public const string DriverTooOld =
            "The NVIDIA driver is older than the runtimes need. Update it, then check again.";
        public const string DriverLink = "Get the latest NVIDIA driver";
        public const string ServerUnreachable =
            "The OccipLab server cannot be reached. Check the connection, and the proxy setting, then check again.";
        public const string ServiceNotRunning =
            "The connector service is not running. Start it, then try the pairing again.";
    }

    private static string? GpuLineOf(IReadOnlyList<GpuStatus> gpus)
    {
        if (gpus.Count == 0)
        {
            return null;
        }

        var driver = gpus.Select(g => g.Driver).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
        var found = $"Found {string.Join(", ", gpus.Select(g => $"{g.Name} ({g.VramMb / 1024} GB)"))}";
        return driver is null ? found : $"{found}, driver {driver}";
    }
}
