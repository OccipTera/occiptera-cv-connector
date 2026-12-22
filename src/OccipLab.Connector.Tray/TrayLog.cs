using System.Text;

namespace OccipLab.Connector.Tray;

/// <summary>
/// The tray's own log, per user, at <c>%LOCALAPPDATA%\OccipLabConnector\logs\tray.log</c> (next to <c>window.json</c>). It records what went wrong in the
/// tray itself: the time, where it was caught, and each exception's type, message and stack. It is never given pipe requests, pairing codes or answers,
/// only the exception, so nothing secret reaches it. Writing never throws: a log that cannot be written must not take the tray down.
/// </summary>
public sealed class TrayLog
{
    public const string FileName = "tray.log";

    /// <summary>The file is rolled to <c>tray.log.1</c> when it passes this size, so the log cannot grow without limit.</summary>
    public const long MaxBytes = 256 * 1024;

    private static readonly object Gate = new();
    private readonly string _path;

    public TrayLog(string path) => _path = path;

    public static TrayLog Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OccipLabConnector", "logs", FileName));

    public string FilePath => _path;

    /// <summary>Appends one entry for the exception. <paramref name="source"/> says where it was caught, in words of our own (never user text).</summary>
    public void Write(string source, Exception exception)
    {
        try
        {
            var text = new StringBuilder();
            text.Append(DateTimeOffset.Now.ToString("O")).Append(' ').AppendLine(source);
            for (var current = exception; current is not null; current = current.InnerException)
            {
                text.Append("  ").Append(current.GetType().FullName).Append(": ").AppendLine(current.Message);
                if (current.StackTrace is { } stack)
                {
                    text.AppendLine(stack);
                }
            }

            lock (Gate)
            {
                var folder = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(folder))
                {
                    Directory.CreateDirectory(folder);
                }

                if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                {
                    File.Move(_path, _path + ".1", overwrite: true);
                }

                File.AppendAllText(_path, text.ToString());
            }
        }
        catch (Exception)
        {
            // Nothing more can be done about a log that cannot be written.
        }
    }
}
