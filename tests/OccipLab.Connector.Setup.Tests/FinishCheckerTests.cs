using System.Text.Json;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Setup.Tests;

internal sealed class FakeStatusSource : IStatusSource
{
    private readonly Queue<StatusDto?> _answers;

    public FakeStatusSource(params StatusDto?[] answers)
    {
        _answers = new Queue<StatusDto?>(answers);
    }

    public int Calls { get; private set; }

    public Exception? Throw { get; set; }

    public Task<StatusDto?> GetAsync(CancellationToken cancellationToken)
    {
        Calls++;
        if (Throw is not null)
        {
            throw Throw;
        }

        return Task.FromResult(_answers.Count > 1 ? _answers.Dequeue() : _answers.Peek());
    }
}

internal sealed class FakeRunKey(bool exists, Exception? failure = null, string? value = null) : IRunValueReader
{
    public const string TrayCommand = "\"C:\\Program Files\\OccipLab Connector\\OccipLab.Connector.Tray.exe\"";

    public string? Asked { get; private set; }

    public string? Read(string valueName)
    {
        Asked = valueName;
        return failure is null ? (exists ? value ?? TrayCommand : null) : throw failure;
    }
}

internal static class Statuses
{
    public static StatusDto Answer(params GpuStatus[] gpus) =>
        new(ConnectorState.Idle, "Desk PC", null, false, false, null, gpus, null, null, null, "0.5.0");

    public static GpuStatus Gpu(string name = "GeForce RTX 3090", string? driver = "581.15") => new(name, 24576, 24000, driver);
}

/// <summary>The finished page's three read-only checks, as the user.</summary>
public sealed class FinishCheckerTests
{
    private static readonly Func<TimeSpan, CancellationToken, Task> NoWait = (_, _) => Task.CompletedTask;

    [Fact]
    public async Task All_three_good_reports_the_service_the_run_key_and_the_first_gpu()
    {
        var runKey = new FakeRunKey(true);
        var checker = new FinishChecker(
            new FakeStatusSource(Statuses.Answer(Statuses.Gpu(), Statuses.Gpu("GeForce GTX 1080", "551.23"))), runKey, delay: NoWait);

        var checks = await checker.RunAsync(CancellationToken.None);

        Assert.Equal(new OccipLab.Connector.Presentation.Setup.FinishChecks(true, true, "GeForce RTX 3090", "581.15"), checks);
        Assert.Equal("OccipLabConnectorTray", runKey.Asked);
    }

    [Fact]
    public async Task A_service_that_answers_on_the_third_try_counts_as_running()
    {
        var source = new FakeStatusSource(null, null, Statuses.Answer(Statuses.Gpu()));
        var checker = new FinishChecker(source, new FakeRunKey(true), delay: NoWait);

        var checks = await checker.RunAsync(CancellationToken.None);

        Assert.True(checks.ServiceAnswers);
        Assert.Equal(3, source.Calls);
    }

    [Fact]
    public async Task A_service_that_never_answers_is_a_warning_after_the_tries_and_the_other_checks_still_run()
    {
        var source = new FakeStatusSource((StatusDto?)null);
        var checker = new FinishChecker(source, new FakeRunKey(true), attempts: 4, delay: NoWait);

        var checks = await checker.RunAsync(CancellationToken.None);

        Assert.False(checks.ServiceAnswers);
        Assert.True(checks.StartsWithWindows);
        Assert.Null(checks.GpuName);
        Assert.Equal(4, source.Calls);
    }

    [Fact]
    public async Task A_source_that_throws_is_the_same_as_a_service_that_does_not_answer()
    {
        var source = new FakeStatusSource((StatusDto?)null) { Throw = new InvalidOperationException("boom") };
        var checker = new FinishChecker(source, new FakeRunKey(true), attempts: 2, delay: NoWait);

        var checks = await checker.RunAsync(CancellationToken.None);

        Assert.False(checks.ServiceAnswers);
    }

    [Fact]
    public async Task No_gpu_in_the_answer_has_no_name_and_no_driver()
    {
        var checker = new FinishChecker(new FakeStatusSource(Statuses.Answer()), new FakeRunKey(true), delay: NoWait);

        var checks = await checker.RunAsync(CancellationToken.None);

        Assert.True(checks.ServiceAnswers);
        Assert.Null(checks.GpuName);
        Assert.Null(checks.DriverVersion);
    }

    [Fact]
    public async Task A_missing_or_unreadable_run_value_is_does_not_start_with_windows_and_never_throws()
    {
        var missing = new FinishChecker(new FakeStatusSource(Statuses.Answer()), new FakeRunKey(false), delay: NoWait);
        var denied = new FinishChecker(new FakeStatusSource(Statuses.Answer()), new FakeRunKey(true, new UnauthorizedAccessException()), delay: NoWait);

        Assert.False((await missing.RunAsync(CancellationToken.None)).StartsWithWindows);
        Assert.False((await denied.RunAsync(CancellationToken.None)).StartsWithWindows);
    }

    [Fact]
    public async Task A_cancel_while_waiting_between_tries_stops_the_checks()
    {
        using var cancel = new CancellationTokenSource();
        var checker = new FinishChecker(
            new FakeStatusSource((StatusDto?)null),
            new FakeRunKey(true),
            delay: (_, token) =>
            {
                cancel.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.RunAsync(cancel.Token));
    }
}

/// <summary>The status call over the pipe: the same request and answer as the tray's, and a service that is not there is a null, not an error.</summary>
public sealed class PipeStatusSourceTests
{
    private static string Answer(StatusDto status) =>
        JsonSerializer.Serialize(new PipeResponse(true, null, JsonSerializer.SerializeToElement(status, PipeJson.Options)), PipeJson.Options);

    [Fact]
    public async Task It_sends_the_status_operation_and_reads_the_status_back()
    {
        string? sent = null;
        var source = new PipeStatusSource((line, _) =>
        {
            sent = line;
            return Task.FromResult(Answer(Statuses.Answer(Statuses.Gpu())));
        });

        var status = await source.GetAsync(CancellationToken.None);

        using var request = JsonDocument.Parse(sent!);
        Assert.Equal("status", request.RootElement.GetProperty("op").GetString());
        Assert.Equal("GeForce RTX 3090", status!.Gpus[0].Name);
        Assert.Equal("0.5.0", status.ConnectorVersion);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_pipe_that_is_not_there_or_does_not_answer_gives_null(Exception failure)
    {
        var source = new PipeStatusSource((_, _) => throw failure);

        Assert.Null(await source.GetAsync(CancellationToken.None));
    }

    public static IEnumerable<object[]> Failures() =>
    [
        [new IOException("no pipe")],
        [new TimeoutException()],
        [new UnauthorizedAccessException()],
        [new OperationCanceledException()],
    ];

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"ok\":false,\"error\":\"Refused.\"}")]
    [InlineData("{\"ok\":true}")]
    public async Task An_answer_that_is_not_a_status_gives_null(string line)
    {
        var source = new PipeStatusSource((_, _) => Task.FromResult(line));

        Assert.Null(await source.GetAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_cancel_by_the_caller_is_not_swallowed()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var source = new PipeStatusSource((_, token) => throw new OperationCanceledException(token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetAsync(cancel.Token));
    }
}
