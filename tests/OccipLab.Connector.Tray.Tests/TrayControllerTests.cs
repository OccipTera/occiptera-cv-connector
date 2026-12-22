using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// What the tray does with the service (04 section 2a): the pause times, the refresh, and the rule that everything goes
/// through the pipe client - the tray never reads the secret store or the config's secret parts (06 section 2 rule 7).
/// </summary>
public sealed class TrayControllerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 43, 0, TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow));

    [Fact]
    public async Task Refresh_maps_the_status_to_the_view()
    {
        var client = new FakePipeClient
        {
            Status = new StatusDto(
                ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null,
                [new GpuStatus("GeForce RTX 3090", 24576, 21504)],
                new CurrentRunStatus("Hive entrance", "tracking.run", 41), null, null, "0.1.0"),
        };
        var controller = new TrayController(client);

        var view = await controller.RefreshAsync(CancellationToken.None);

        Assert.Equal("Busy", view.StateLabel);
        Assert.Contains("status", client.Calls);
    }

    [Fact]
    public async Task Exit_sends_shutdown_to_the_service()
    {
        var client = new FakePipeClient();
        var controller = new TrayController(client);

        await controller.ExitAsync(CancellationToken.None);

        Assert.Equal(["shutdown"], client.Calls);
    }

    [Fact]
    public async Task Exit_with_the_service_already_down_is_not_an_error()
    {
        var client = new FakePipeClient { FailWith = new ServiceNotRunningException() };
        var controller = new TrayController(client);

        await controller.ExitAsync(CancellationToken.None);

        Assert.Contains("shutdown", client.Calls);
    }

    [Fact]
    public async Task Exit_refused_by_the_service_still_reports_the_refusal()
    {
        var client = new FakePipeClient { FailWith = new PipeCallFailedException("This account cannot control the connector.") };
        var controller = new TrayController(client);

        await Assert.ThrowsAsync<PipeCallFailedException>(() => controller.ExitAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Opening_with_the_service_running_starts_nothing()
    {
        var client = new FakePipeClient();
        var starts = new List<ElevatedStart>();
        var controller = new TrayController(client);

        var result = await controller.EnsureServiceRunningAsync(s => { starts.Add(s); return Task.FromResult(new ElevatedResult(ElevatedOutcome.Done)); }, @"C:\Windows\System32");

        Assert.Equal(ServiceStartResult.AlreadyRunning, result);
        Assert.Empty(starts);
    }

    [Fact]
    public async Task Opening_with_the_service_stopped_starts_it_with_the_fixed_elevated_command_and_waits_for_the_pipe()
    {
        var client = new FakePipeClient { FailWith = new ServiceNotRunningException() };
        var starts = new List<ElevatedStart>();
        var controller = new TrayController(client);

        var result = await controller.EnsureServiceRunningAsync(
            s =>
            {
                starts.Add(s);
                client.FailWith = null; // the service is up once sc.exe has run
                return Task.FromResult(new ElevatedResult(ElevatedOutcome.Done));
            },
            @"C:\Windows\System32",
            _ => Task.CompletedTask);

        Assert.Equal(ServiceStartResult.Started, result);
        var start = Assert.Single(starts);
        Assert.Equal(SafeLaunch.StartServiceStart(@"C:\Windows\System32"), start);
    }

    [Fact]
    public async Task Opening_while_the_service_is_shutting_down_waits_for_it_to_go_and_then_starts_it()
    {
        var client = new FakePipeClient { FailWith = new PipeCallFailedException(ControlMessages.ShuttingDown) };
        var starts = new List<ElevatedStart>();
        var polls = 0;
        var controller = new TrayController(client);

        var result = await controller.EnsureServiceRunningAsync(
            s =>
            {
                starts.Add(s);
                client.FailWith = null;
                return Task.FromResult(new ElevatedResult(ElevatedOutcome.Done));
            },
            @"C:\Windows\System32",
            _ =>
            {
                // The service is still exiting for two polls, then its pipe is gone.
                if (++polls == 2)
                {
                    client.FailWith = new ServiceNotRunningException();
                }

                return Task.CompletedTask;
            });

        Assert.Equal(ServiceStartResult.Started, result);
        Assert.Single(starts);
        Assert.True(polls >= 2);
    }

    [Fact]
    public async Task Opening_with_a_service_that_refuses_for_another_reason_counts_as_running()
    {
        var client = new FakePipeClient { FailWith = new PipeCallFailedException("This account cannot control the connector.") };
        var controller = new TrayController(client);

        var result = await controller.EnsureServiceRunningAsync(
            _ => throw new InvalidOperationException("must not start"), @"C:\Windows\System32");

        Assert.Equal(ServiceStartResult.AlreadyRunning, result);
    }

    [Fact]
    public async Task Opening_with_a_refused_administrator_prompt_changes_nothing()
    {
        var client = new FakePipeClient { FailWith = new ServiceNotRunningException() };
        var controller = new TrayController(client);

        var result = await controller.EnsureServiceRunningAsync(
            _ => Task.FromResult(new ElevatedResult(ElevatedOutcome.Cancelled)), @"C:\Windows\System32", _ => Task.CompletedTask);

        Assert.Equal(ServiceStartResult.Declined, result);
    }

    [Fact]
    public async Task Opening_when_the_start_fails_or_the_service_never_answers_says_failed()
    {
        var client = new FakePipeClient { FailWith = new ServiceNotRunningException() };
        var controller = new TrayController(client);

        var failed = await controller.EnsureServiceRunningAsync(
            _ => Task.FromResult(new ElevatedResult(ElevatedOutcome.Failed, 1060)), @"C:\Windows\System32", _ => Task.CompletedTask);
        var silent = await controller.EnsureServiceRunningAsync(
            _ => Task.FromResult(new ElevatedResult(ElevatedOutcome.Done)), @"C:\Windows\System32", _ => Task.CompletedTask);

        Assert.Equal(ServiceStartResult.Failed, failed);
        Assert.Equal(ServiceStartResult.Failed, silent);
    }

    [Fact]
    public async Task Refresh_with_no_service_says_the_service_is_not_running()
    {
        var client = new FakePipeClient { FailWith = new ServiceNotRunningException() };
        var controller = new TrayController(client);

        var view = await controller.RefreshAsync(CancellationToken.None);

        Assert.Equal("Service not running", view.StateLabel);
        Assert.Equal(TrayIcon.ServiceNotRunning, view.Icon);
    }

    [Fact]
    public async Task Pause_until_resumed_sends_no_time()
    {
        var client = new FakePipeClient();
        var controller = new TrayController(client, () => Now);

        await controller.PauseUntilResumedAsync(CancellationToken.None);

        Assert.Contains("pause", client.Calls);
    }

    [Fact]
    public async Task Pause_one_hour_sends_now_plus_one_hour()
    {
        var client = new FakePipeClient();
        var controller = new TrayController(client, () => Now);

        await controller.PauseOneHourAsync(CancellationToken.None);

        Assert.Contains($"pause:{Now.AddHours(1):O}", client.Calls);
    }

    [Fact]
    public async Task Pause_until_tomorrow_sends_eight_oclock_the_next_day()
    {
        var client = new FakePipeClient();
        var controller = new TrayController(client, () => Now);

        await controller.PauseUntilTomorrowAsync(CancellationToken.None);

        var tomorrow = new DateTimeOffset(Now.Date.AddDays(1).AddHours(8), Now.Offset);
        Assert.Contains($"pause:{tomorrow:O}", client.Calls);
    }

    [Fact]
    public async Task Resume_stop_pair_checks_and_logs_go_to_the_service()
    {
        var client = new FakePipeClient();
        var controller = new TrayController(client);

        await controller.ResumeAsync(CancellationToken.None);
        await controller.StopCurrentRunAsync(CancellationToken.None);
        var pair = await controller.PairAsync("ABCDEF12", "Desk PC", CancellationToken.None);
        var checks = await controller.RunChecksAsync(CancellationToken.None);
        var logs = await controller.GetLogsFolderAsync(CancellationToken.None);

        Assert.Contains("resume", client.Calls);
        Assert.Contains("stop", client.Calls);
        Assert.Contains("pair:ABCDEF12:Desk PC", client.Calls);
        Assert.Contains("checks", client.Calls);
        Assert.Contains("logs", client.Calls);
        Assert.True(pair.Ok);
        Assert.NotEmpty(checks);
        Assert.Equal(client.LogsFolder, logs);
    }

    /// <summary>
    /// The tray holds no secret (04 section 2a, 06 section 2 rule 7): everything of the machine the tray shows comes from the
    /// pipe, and the pipe's <see cref="StatusDto"/> has no field for a credential, a run token or a signed link - so a status
    /// that carries one cannot even be expressed.
    /// </summary>
    [Fact]
    public void The_status_the_tray_shows_has_no_field_for_a_secret()
    {
        var properties = typeof(StatusDto).GetProperties()
            .Select(p => p.Name.ToLowerInvariant())
            .ToList();

        Assert.DoesNotContain("credential", properties);
        Assert.DoesNotContain("token", properties);
        Assert.DoesNotContain("apikey", properties);
        Assert.DoesNotContain("url", properties);
        Assert.DoesNotContain("link", properties);
    }
}
