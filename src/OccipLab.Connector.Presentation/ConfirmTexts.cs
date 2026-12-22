namespace OccipLab.Connector.Presentation;

/// <summary>One confirmation, in words: the question, the sentence, the action and how the action looks.</summary>
/// <param name="Danger">The action cannot be undone: its button is red and its icon the danger colour.</param>
/// <param name="Glyph">The icon beside the question (a name of the window's icon set).</param>
/// <param name="ConfirmGlyph">An icon on the action's button, or null.</param>
public sealed record ConfirmText(string Title, string Message, string ConfirmButton, bool Danger, string Glyph, string? ConfirmGlyph = null);

/// <summary>
/// The window's confirmations in the mocks' exact words (<c>confirm-dialogs-*.png</c> and the downloads popup's stop). The name of a job
/// is put between typographic quotes; a job without a name is spoken of by its kind only.
/// </summary>
public static class ConfirmTexts
{
    public static ConfirmText StopJob(string kindWord, string? jobName) => new(
        "Stop this job?",
        $"{Subject(kindWord, jobName)} stops and is marked as stopped by you. The web app offers to run it again.",
        "Stop job",
        false,
        "cstop");

    public static ConfirmText ForceStop() => new(
        "Force stop now?",
        "The job is ended at once and may lose the work since its last save.",
        "Force stop",
        true,
        "talert");

    public static ConfirmText Detach() => new(
        "Detach this computer?",
        "OccipLab will no longer send jobs here and this computer’s credential is deleted. Windows will ask for an administrator.",
        "Detach",
        true,
        "unplug",
        "shield");

    public static ConfirmText TurnOffGpuInUse(string kindWord, string? jobName) => new(
        "Turn off this GPU?",
        $"It is running {Subject(kindWord, jobName)}. The job keeps running; no new jobs will be sent to this GPU.",
        "Turn off",
        false,
        "power");

    /// <summary>The inline question in the downloads popup when a job waits for the download being stopped.</summary>
    public static ConfirmText StopDownloadWithJob(string jobKind, string? jobName) => new(
        "Stop this download?",
        jobName is { Length: > 0 }
            ? $"The {jobKind.ToLowerInvariant()} job “{jobName}” is waiting for it and will stop too."
            : $"The {jobKind.ToLowerInvariant()} job is waiting for it and will stop too.",
        "Stop download and job",
        true,
        "talert");

    private static string Subject(string kindWord, string? jobName) =>
        jobName is { Length: > 0 } ? $"{kindWord} “{jobName}”" : $"The {kindWord.ToLowerInvariant()} job";
}
