using System.ComponentModel;
using System.Diagnostics;
using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>The only two elevated starts the window makes: fixed programs, fixed arguments, the administrator verb.</summary>
public sealed class ElevatedLaunchTests
{
    [Fact]
    public void Detach_runs_unpair_from_the_programs_own_folder()
    {
        var start = SafeLaunch.DetachStart(@"C:\Program Files\OccipLab Connector\");

        Assert.Equal(@"C:\Program Files\OccipLab Connector\occiplab-connector.exe", start.FileName);
        Assert.Equal("unpair", start.Arguments);
    }

    [Fact]
    public void Start_it_runs_sc_from_the_system_folder_with_the_service_name()
    {
        var start = SafeLaunch.StartServiceStart(@"C:\Windows\System32");

        Assert.Equal(@"C:\Windows\System32\sc.exe", start.FileName);
        Assert.Equal("start OccipLabConnector", start.Arguments);
    }

    [Fact]
    public async Task The_start_uses_the_administrator_verb_a_hidden_window_and_the_shell()
    {
        ProcessStartInfo? seen = null;

        var result = await SafeLaunch.RunElevatedAsync(
            SafeLaunch.DetachStart(@"C:\App"),
            (info, _) =>
            {
                seen = info;
                return Task.FromResult(0);
            },
            _ => true);

        Assert.Equal(ElevatedOutcome.Done, result.Outcome);
        Assert.NotNull(seen);
        Assert.Equal("runas", seen!.Verb);
        Assert.True(seen.UseShellExecute);
        Assert.Equal(ProcessWindowStyle.Hidden, seen.WindowStyle);
        Assert.Equal("unpair", seen.Arguments);
    }

    [Fact]
    public async Task A_refused_administrator_prompt_is_cancelled_and_changes_nothing()
    {
        var result = await SafeLaunch.RunElevatedAsync(
            SafeLaunch.DetachStart(@"C:\App"),
            (_, _) => throw new Win32Exception(1223, "The operation was canceled by the user."),
            _ => true);

        Assert.Equal(ElevatedOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public async Task A_program_that_is_not_there_is_not_started()
    {
        var started = false;

        var result = await SafeLaunch.RunElevatedAsync(
            SafeLaunch.DetachStart(@"C:\App"),
            (_, _) =>
            {
                started = true;
                return Task.FromResult(0);
            },
            _ => false);

        Assert.Equal(ElevatedOutcome.ProgramMissing, result.Outcome);
        Assert.False(started);
    }

    [Theory]
    [InlineData(5, ElevatedOutcome.Failed)]
    [InlineData(1056, ElevatedOutcome.Done)]
    [InlineData(0, ElevatedOutcome.Done)]
    public async Task The_exit_code_decides_whether_it_worked(int exitCode, ElevatedOutcome expected)
    {
        var result = await SafeLaunch.RunElevatedAsync(
            SafeLaunch.StartServiceStart(@"C:\Windows\System32"), (_, _) => Task.FromResult(exitCode), _ => true);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(exitCode, result.ExitCode);
    }

    [Fact]
    public async Task Another_start_failure_is_a_failure_not_a_crash()
    {
        var result = await SafeLaunch.RunElevatedAsync(
            SafeLaunch.DetachStart(@"C:\App"),
            (_, _) => throw new Win32Exception(2, "not found"),
            _ => true);

        Assert.Equal(ElevatedOutcome.Failed, result.Outcome);
    }
}
