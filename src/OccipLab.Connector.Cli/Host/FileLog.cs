using System.Security;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Cli.Host;

/// <summary>
/// The connector's log file (Q35): one line per entry under the log folder, <c>UTC time level message</c>, every line through the
/// sanitizer so nothing that came from outside the connector (a worker's output, a network error) can reach the file. The file
/// rolls at 10 MB keeping five files, one lock makes it safe for the loop and the pipe answering at once, and a log that cannot
/// be written is dropped: logging must never take the service down.
/// </summary>
public sealed class FileLog : ILog, IDisposable
{
    private readonly string _path;
    private readonly object _gate = new();

    public FileLog(string logsFolder)
    {
        _path = Path.Combine(logsFolder, Defaults.LogFileName);
    }

    public string FilePath => _path;

    public void Info(string message) => Write("info", message);

    public void Warning(string message) => Write("warning", message);

    public void Fatal(string message) => Write("fatal", message);

    private void Write(string level, string message)
    {
        var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} {level} {LogSanitizer.Redact(message)}";
        lock (_gate)
        {
            try
            {
                RollIfNeeded();
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.AppendAllText(_path, line + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
            {
                // A log that cannot be written is dropped, not thrown.
            }
        }
    }

    private void RollIfNeeded()
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length < Defaults.MaxLogBytes)
        {
            return;
        }

        // connector.log.4 -> dropped, .3 -> .4, ... .1 -> .2, connector.log -> .1: five files kept, oldest gone.
        var oldest = _path + "." + (Defaults.MaxLogFiles - 1);
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = Defaults.MaxLogFiles - 2; i >= 1; i--)
        {
            var from = _path + "." + i;
            if (File.Exists(from))
            {
                File.Move(from, _path + "." + (i + 1), overwrite: true);
            }
        }

        File.Move(_path, _path + ".1", overwrite: true);
    }

    public void Dispose()
    {
        // Nothing to release: the file is opened per line.
    }
}
