namespace OccipLab.Connector.Workloop;

/// <summary>
/// The minimal log the work loop writes to: plain sentences for the connector log file. A message must never hold the value of a
/// <see cref="OccipLab.Connector.Security.Secret"/>; the loop never puts one in a message, and the log file is sanitized on top.
/// </summary>
public interface ILog
{
    void Info(string message);

    void Warning(string message);

    void Fatal(string message);
}
