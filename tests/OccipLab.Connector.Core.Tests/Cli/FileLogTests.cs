using OccipLab.Connector.Cli;
using OccipLab.Connector.Cli.Host;
using OccipLab.Connector.Security;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The connector's log file (Q35): a line per entry with the UTC time and the level, every line through the sanitizer, a
/// roll at 10 MB keeping five files, and concurrent writers that never lose the file to an exception.
/// </summary>
public sealed class FileLogTests : IDisposable
{
    private readonly string _folder;

    public FileLogTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "occiplab-connector-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private FileLog Log() => new(_folder);

    [Fact]
    public void A_line_carries_the_utc_time_the_level_and_the_message()
    {
        Log().Info("the work loop is running");

        var line = File.ReadLines(Log().FilePath).Single();
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} info the work loop is running$", line);
    }

    [Theory]
    [InlineData("warning", "something is slow")]
    [InlineData("fatal", "the run could not be settled")]
    public void Every_level_is_written(string level, string message)
    {
        var log = Log();
        switch (level)
        {
            case "warning":
                log.Warning(message);
                break;
            default:
                log.Fatal(message);
                break;
        }

        Assert.Contains(level + " " + message, File.ReadAllText(log.FilePath));
    }

    [Fact]
    public void A_credential_in_a_message_never_reaches_the_file()
    {
        Log().Warning("the request failed with credential cvfc_PL1.AG1.secret-value in the header");

        var text = File.ReadAllText(Log().FilePath);
        Assert.DoesNotContain("cvfc_PL1.AG1.secret-value", text);
        Assert.Contains(LogSanitizer.Replacement, text);
    }

    [Fact]
    public void A_signed_link_in_a_message_loses_its_query_string()
    {
        Log().Info("fetching https://host/container/blob?sig=abc123&se=2026-01-01");

        var text = File.ReadAllText(Log().FilePath);
        Assert.DoesNotContain("sig=abc123", text);
    }

    [Fact]
    public void The_file_rolls_at_ten_megabytes_and_keeps_five_files()
    {
        var log = Log();
        // Just over the 10 MB limit in one line, so the roll happens on the next write.
        log.Info(new string('a', (int)Defaults.MaxLogBytes));

        var before = File.Exists(log.FilePath + ".1");
        Assert.False(before);

        log.Info("after the roll");

        Assert.True(File.Exists(log.FilePath + ".1"));
        Assert.Contains("after the roll", File.ReadAllText(log.FilePath));
        Assert.Contains(new string('a', 100), File.ReadAllText(log.FilePath + ".1"));
        Assert.False(File.Exists(log.FilePath + "." + Defaults.MaxLogFiles));
    }

    [Fact]
    public void Five_writers_at_once_never_lose_the_file_and_all_lines_are_whole()
    {
        var log = Log();
        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        Parallel.For(0, 5, writer =>
        {
            try
            {
                for (var i = 0; i < 200; i++)
                {
                    log.Info($"writer {writer} line {i}");
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        Assert.Empty(exceptions);
        var lines = File.ReadLines(log.FilePath).ToList();
        Assert.Equal(1000, lines.Count);
        Assert.All(lines, line => Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} info writer \d line \d{1,3}$", line));
    }
}
