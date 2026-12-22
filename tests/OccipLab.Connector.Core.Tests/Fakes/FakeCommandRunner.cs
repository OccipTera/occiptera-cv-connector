using OccipLab.Connector.Gpu;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>The command runner the GPU probe calls: a test decides what nvidia-smi says.</summary>
public sealed class FakeCommandRunner : ICommandRunner
{
    public List<(string File, string Arguments)> Calls { get; } = [];

    /// <summary>The arguments exactly as they were passed: a program receives them one by one, so a space inside one matters.</summary>
    public List<IReadOnlyList<string>> ArgumentLists { get; } = [];

    public CommandResult Result { get; set; } = new(0, string.Empty);

    public Exception? Error { get; set; }

    public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        Calls.Add((fileName, string.Join(' ', arguments)));
        ArgumentLists.Add(arguments);
        if (Error is not null)
        {
            throw Error;
        }

        return Task.FromResult(Result);
    }
}
