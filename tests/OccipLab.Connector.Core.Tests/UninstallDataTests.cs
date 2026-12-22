using OccipLab.Connector.Paths;
using OccipLab.Connector.Service;

namespace OccipLab.Connector.Core.Tests;

public sealed class UninstallDataTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fc-un-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void An_uninstall_removes_the_data_and_keeps_only_the_logs()
    {
        var data = Path.Combine(_root, "data");
        var paths = new ConnectorPaths(data, Path.Combine(data, "config"), Path.Combine(data, "logs"));
        foreach (var folder in new[] { "config", "logs", "layers", "runs", "cache" })
        {
            Directory.CreateDirectory(Path.Combine(data, folder));
            File.WriteAllText(Path.Combine(data, folder, "x.txt"), "x");
        }

        File.WriteAllText(Path.Combine(data, "credential.bin"), "secret");

        var skipped = DataFolderCleaner.RemoveAllButLogs(paths);

        Assert.Equal(0, skipped);
        Assert.Equal(["logs"], Directory.GetFileSystemEntries(data).Select(e => Path.GetFileName(e)!).ToArray());
        Assert.True(File.Exists(Path.Combine(data, "logs", "x.txt")));
    }

    [Fact]
    public void A_missing_data_folder_is_not_an_error()
    {
        var paths = new ConnectorPaths(Path.Combine(_root, "none"), Path.Combine(_root, "none", "config"), Path.Combine(_root, "none", "logs"));
        Assert.Equal(0, DataFolderCleaner.RemoveAllButLogs(paths));
    }

    [Fact]
    public async Task The_service_is_started_after_it_is_registered_and_already_running_counts_as_started()
    {
        var seen = new List<string>();
        var installer = new ScServiceInstaller((args, _) =>
        {
            seen.Add(args[0]);
            return Task.FromResult(args[0] == "start" ? 1056 : 0);
        }, () => true);

        Assert.True(await installer.StartAsync(CancellationToken.None));
        Assert.Equal(["start"], seen);
        Assert.False(await new ScServiceInstaller((_, _) => Task.FromResult(5), () => true).StartAsync(CancellationToken.None));
    }
}
