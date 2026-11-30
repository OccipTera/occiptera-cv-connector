using System.Buffers;

namespace FoundryConnector.Setup;

/// <summary>
/// The one thing a person types that reaches the MSI: the install folder (as the MSI property <c>APPLICATION_FOLDER</c>). It must be a full local path on a
/// drive: no network share, no relative or dotted path, no characters a property or a file name cannot hold, and not a drive's root (the program and its
/// PATH entry would land in <c>C:\</c>).
/// </summary>
internal static class InstallFolderRule
{
    public const int MaxLength = 200;

    private static readonly SearchValues<char> Forbidden = SearchValues.Create("\"<>|*?;[]%\0");
    private static readonly SearchValues<char> InvalidPath = SearchValues.Create(Path.GetInvalidPathChars());

    /// <summary>The folder as it is handed to the installer (trimmed, no trailing separator), or null when it is not acceptable.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var folder = text.Trim().TrimEnd('\\', '/');
        if (folder.Length < 4 || folder.Length > MaxLength)
        {
            return null;
        }

        // A drive letter, a colon and a separator: not a UNC path (\\server\share), not a device path (\\?\), not relative.
        if (!char.IsAsciiLetter(folder[0]) || folder[1] != ':' || (folder[2] != '\\' && folder[2] != '/'))
        {
            return null;
        }

        if (folder.AsSpan().IndexOfAny(Forbidden) >= 0 || folder.AsSpan().IndexOfAny(InvalidPath) >= 0 || folder.AsSpan(2).Contains(':'))
        {
            return null;
        }

        var parts = folder[3..].Split(['\\', '/']);
        if (parts.Any(part => part.Length == 0 || part == "." || part == ".." || part.EndsWith(' ') || part.EndsWith('.')))
        {
            return null;
        }

        return folder.Replace('/', '\\');
    }
}
