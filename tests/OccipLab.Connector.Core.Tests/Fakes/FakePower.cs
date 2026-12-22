using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>The machine's power: a test puts it on battery, and counts the holds the loop keeps while a run is active.</summary>
public sealed class FakePower : IPowerRequest
{
    public bool OnBattery { get; set; }

    public int ActiveHolds { get; private set; }

    public List<string> Reasons { get; } = [];

    public IDisposable HoldSystemAwake(string reason)
    {
        ActiveHolds++;
        Reasons.Add(reason);
        return new Hold(() => ActiveHolds--);
    }

    private sealed class Hold(Action onRelease) : IDisposable
    {
        private Action? _onRelease = onRelease;

        public void Dispose()
        {
            _onRelease?.Invoke();
            _onRelease = null;
        }
    }
}
