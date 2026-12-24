using System.Buffers;

namespace OccipLab.Connector.Setup;

/// <summary>
/// The one thing a person types that reaches the MSI: the install folder (as the MSI property <c>APPLICATION_FOLDER</c>). The connector's program runs as
/// a service, so a person without administrator rights must not be able to choose a folder they can write to: the folder must be inside Program Files.
/// It must also be a full local path on a drive: no network share, no relative or dotted path, no reserved device name, no characters a property or a
/// file name cannot hold.
/// </summary>
internal static class InstallFolderRule
{
    public const int MaxLength = 200;

    private static readonly SearchValues<char> Forbidden = SearchValues.Create("\"<>|*?;[]%\0");
    private static readonly SearchValues<char> InvalidPath = SearchValues.Create(Path.GetInvalidPathChars());

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>The folders Windows keeps for programs (<c>ProgramFiles</c> and <c>ProgramW6432</c>), once each.</summary>
    public static IReadOnlyList<string> ProgramFilesRoots() =>
        new[]
        {
            Environment.GetEnvironmentVariable("ProgramW6432"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetEnvironmentVariable("ProgramFiles"),
        }
        .Where(root => !string.IsNullOrWhiteSpace(root))
        .Select(root => root!.Trim().TrimEnd('\\', '/'))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>
    /// The folder as it is handed to the installer (trimmed, no trailing separator), or null when it is not acceptable: it must lie inside one of
    /// <paramref name="allowedRoots"/> (never be one).
    /// </summary>
    public static string? Normalize(string? text, IReadOnlyList<string> allowedRoots)
    {
        var folder = Shape(text);
        if (folder is null)
        {
            return null;
        }

        foreach (var root in allowedRoots)
        {
            var prefix = root.Trim().TrimEnd('\\', '/') + "\\";
            if (folder.Length > prefix.Length && folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return folder;
            }
        }

        return null;
    }

    /// <summary>
    /// The folder the installed tray runs from, read from the machine's Run value (<c>"C:\...\OccipLab.Connector.Tray.exe"</c>): what an update or a repair
    /// must keep. Null when the value is missing, names another program, or its folder would not be accepted today.
    /// </summary>
    public static string? FromTrayCommand(string? runValue, IReadOnlyList<string> allowedRoots)
    {
        if (string.IsNullOrWhiteSpace(runValue))
        {
            return null;
        }

        var text = runValue.Trim();
        string path;
        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            path = close < 0 ? text[1..] : text[1..close];
        }
        else
        {
            path = text;
        }

        if (!path.EndsWith("\\" + SetupLaunches.TrayFileName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Normalize(path[..^(SetupLaunches.TrayFileName.Length + 1)], allowedRoots);
    }

    /// <summary>The checks that do not depend on where Program Files is: a full local path made of ordinary names.</summary>
    private static string? Shape(string? text)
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
        if (parts.Any(part => part.Length == 0 || part == "." || part == ".." || part.EndsWith(' ') || part.EndsWith('.') || IsReserved(part)))
        {
            return null;
        }

        return folder.Replace('/', '\\');
    }

    /// <summary>A device name (CON, NUL, COM1 ...) is reserved with or without an extension.</summary>
    private static bool IsReserved(string part)
    {
        var dot = part.IndexOf('.');
        return ReservedNames.Contains(dot < 0 ? part : part[..dot]);
    }
}
