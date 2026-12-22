using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>The loop's log, captured: a test asserts what the loop said and that no secret value reached it.</summary>
public sealed class FakeLog : ILog
{
    public List<string> Infos { get; } = [];

    public List<string> Warnings { get; } = [];

    public List<string> Fatals { get; } = [];

    public IReadOnlyList<string> All => [.. Infos, .. Warnings, .. Fatals];

    public void Info(string message) => Infos.Add(message);

    public void Warning(string message) => Warnings.Add(message);

    public void Fatal(string message) => Fatals.Add(message);
}
