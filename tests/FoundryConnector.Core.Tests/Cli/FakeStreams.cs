using FoundryConnector.Cli;
using FoundryConnector.Core.Tests.Fakes;
using FoundryConnector.Platform;

namespace FoundryConnector.Core.Tests.Cli;

/// <summary>The streams and folders a command test gives it: the command writes to the buffers, the test reads them back.</summary>
public sealed class FakeStreams : IDisposable
{
    public FakeStreams(IPaths? paths = null)
    {
        Out = new StringWriter();
        Err = new StringWriter();
        Paths = paths ?? new FakePaths(CreateTempFolder());
    }

    public StringWriter Out { get; }

    public StringWriter Err { get; }

    public IPaths Paths { get; }

    public string OutText => Out.ToString();

    public string ErrText => Err.ToString();

    public CommandContext Context(string[] args) => new()
    {
        Args = args,
        Out = Out,
        Err = Err,
        Paths = Paths,
    };

    private static string CreateTempFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "foundry-connector-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Paths.Data, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        Out.Dispose();
        Err.Dispose();
        GC.SuppressFinalize(this);
    }
}
