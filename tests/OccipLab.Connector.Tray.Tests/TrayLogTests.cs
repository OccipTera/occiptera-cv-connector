namespace OccipLab.Connector.Tray.Tests;

/// <summary>The tray's own log (bug 45): it records the exception, writes nothing but the exception, rolls at its size cap and never throws.</summary>
public sealed class TrayLogTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tray-log-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static Exception Thrown()
    {
        try
        {
            throw new InvalidOperationException("outer", new TimeoutException("inner"));
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Fact]
    public void An_exception_is_written_with_its_type_message_and_stack_and_the_folder_is_made()
    {
        var path = Path.Combine(_folder, "logs", TrayLog.FileName);
        new TrayLog(path).Write("Unhandled exception on the UI thread", Thrown());

        var text = File.ReadAllText(path);
        Assert.Contains("Unhandled exception on the UI thread", text, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: outer", text, StringComparison.Ordinal);
        Assert.Contains("System.TimeoutException: inner", text, StringComparison.Ordinal);
        Assert.Contains(nameof(Thrown), text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_writer_takes_only_a_source_label_and_the_exception_so_a_pairing_code_or_token_cannot_reach_the_log()
    {
        // No request, code or answer is passed in: the only free text is the exception the caller catches and a label of our own.
        var parameters = typeof(TrayLog).GetMethod(nameof(TrayLog.Write))!.GetParameters();
        Assert.Equal([typeof(string), typeof(Exception)], parameters.Select(p => p.ParameterType).ToArray());

        var path = Path.Combine(_folder, TrayLog.FileName);
        new TrayLog(path).Write("Pairing failed unexpectedly", new TimeoutException("the pipe did not answer"));
        Assert.DoesNotContain("ABCD", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void The_file_rolls_past_its_cap_and_an_unwritable_path_does_not_throw()
    {
        var path = Path.Combine(_folder, TrayLog.FileName);
        Directory.CreateDirectory(_folder);
        File.WriteAllText(path, new string('x', (int)TrayLog.MaxBytes + 1));
        new TrayLog(path).Write("after the cap", Thrown());

        Assert.True(File.Exists(path + ".1"));
        Assert.True(new FileInfo(path).Length < TrayLog.MaxBytes);

        // A file where the folder should be: the write fails inside and is swallowed.
        new TrayLog(Path.Combine(path + ".1", "inside-a-file", TrayLog.FileName)).Write("cannot write", Thrown());
    }
}
