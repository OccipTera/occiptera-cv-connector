namespace OccipLab.Connector.Core.Tests.Fakes;

internal static class TestHelpers
{
    /// <summary>Waits until a condition holds, so a test asserts the loop's state without racing its continuations.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the condition did not hold in time");
            }

            await Task.Delay(5);
        }
    }
}
