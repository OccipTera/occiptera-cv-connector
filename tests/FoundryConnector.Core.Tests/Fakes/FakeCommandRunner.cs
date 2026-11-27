using FoundryConnector.Gpu;

namespace FoundryConnector.Core.Tests.Fakes;

/// <summary>The command runner the GPU probe calls: a test decides what nvidia-smi says.</summary>
public sealed class FakeCommandRunner : ICommandRunner
{
    public List<(string File, string Arguments)> Calls { get; } = [];

    public CommandResult Result { get; set; } = new(0, string.Empty);

    public Exception? Error { get; set; }

    public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        Calls.Add((fileName, string.Join(' ', arguments)));
        if (Error is not null)
        {
            throw Error;
        }

        return Task.FromResult(Result);
    }
}
