using System.ComponentModel;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation.Setup;

namespace OccipLab.Connector.Setup.Tests;

internal sealed class FakeEngine : ISetupEngine
{
    public List<string> Calls { get; } = [];

    public int? Quit_ { get; private set; }

    public void Plan(SetupOperation operation) => Calls.Add("plan " + operation);

    public void Apply() => Calls.Add("apply");

    public void SetInstallFolder(string folder) => Calls.Add("folder " + folder);

    public void Quit(int exitCode)
    {
        Calls.Add("quit " + exitCode);
        Quit_ = exitCode;
    }
}

internal sealed class FakeStarter : IProcessStarter
{
    public List<ProcessSpec> Started { get; } = [];

    public List<ProcessSpec> Ran { get; } = [];

    public Exception? StartFails { get; set; }

    public Exception? RunFails { get; set; }

    public void Start(ProcessSpec spec)
    {
        if (StartFails is not null)
        {
            throw StartFails;
        }

        Started.Add(spec);
    }

    public Task<int> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        Ran.Add(spec);
        return RunFails is null ? Task.FromResult(0) : Task.FromException<int>(RunFails);
    }
}

/// <summary>The setup program's decisions: which page each engine event and each button leads to, with the engine, the shell and the checks faked.</summary>
public sealed class SetupFlowTests
{
    private const string Folder = @"C:\Program Files\OccipLab Connector";

    private sealed class Rig
    {
        public Rig(SetupDisplay display = SetupDisplay.Full, SetupRequest request = SetupRequest.Install, StatusDto? status = null, bool runKey = true)
        {
            Status = new FakeStatusSource(status ?? Statuses.Answer(Statuses.Gpu()));
            Mode = new SetupMode(display, request);
            Flow = new SetupFlow(
                new SetupViewModel(),
                Mode,
                Engine,
                new FinishChecker(Status, new FakeRunKey(runKey), delay: (_, _) => Task.CompletedTask),
                Starter,
                path => Existing.Contains(path),
                @"C:\Windows\System32",
                Roots,
                () => InstalledTray,
                message => Logged.Add(message));
        }

        public static readonly string[] Roots = [@"C:\Program Files"];

        public string? InstalledTray { get; set; }

        public List<string> Logged { get; } = [];

        public SetupMode Mode { get; }

        public FakeEngine Engine { get; } = new();

        public FakeStarter Starter { get; } = new();

        public FakeStatusSource Status { get; }

        public HashSet<string> Existing { get; } = [@"C:\Program Files\OccipLab Connector\OccipLab.Connector.Tray.exe", @"C:\Temp\setup.log"];

        public SetupFlow Flow { get; }

        public int Changes { get; private set; }

        public SetupViewModel View => Flow.View;

        public Rig Watch()
        {
            Flow.Changed += () => Changes++;
            return this;
        }

        public Rig Detect(string? installed = null, bool newer = false, string? thisVersion = "0.5.0")
        {
            Flow.Detected(new SetupStart(installed, thisVersion!, newer, Mode.Request == SetupRequest.Uninstall, Mode.Request == SetupRequest.Repair, Folder));
            return this;
        }
    }

    // ---- Detect: which first page, and what runs by itself ----

    [Fact]
    public void A_first_install_asks_on_the_welcome_page_and_plans_nothing_yet()
    {
        var rig = new Rig().Detect();

        Assert.Equal(SetupPage.Welcome, rig.View.Page);
        Assert.Empty(rig.Engine.Calls);
    }

    [Fact]
    public void Install_plans_with_the_folder_then_applies_when_the_plan_is_complete()
    {
        var rig = new Rig().Detect();

        rig.Flow.PrimaryClicked();
        Assert.Equal(SetupPage.Progress, rig.View.Page);
        Assert.Equal([$"folder {Folder}", "plan Install"], rig.Engine.Calls);

        rig.Flow.Planned(true, 0);
        Assert.Equal([$"folder {Folder}", "plan Install", "apply"], rig.Engine.Calls);
        Assert.True(rig.Flow.IsApplying);
    }

    [Fact]
    public void An_update_plans_without_asking_for_a_folder()
    {
        var rig = new Rig().Detect("0.4.0");
        Assert.Equal(SetupPage.WelcomeUpdate, rig.View.Page);

        rig.Flow.PrimaryClicked();

        Assert.Equal([$"folder {Folder}", "plan Update"], rig.Engine.Calls);
        Assert.Equal(SetupPage.Progress, rig.View.Page);
        Assert.Equal("Updating OccipLab Connector", rig.View.Title);
    }

    [Fact]
    public void The_options_page_takes_a_valid_folder_and_the_install_then_uses_it()
    {
        var rig = new Rig().Detect();
        rig.Flow.LinkClicked();
        Assert.Equal(SetupPage.Options, rig.View.Page);

        rig.Flow.PrimaryClicked(@"C:\Program Files\Apps\OccipLab\");
        Assert.Equal(SetupPage.Welcome, rig.View.Page);
        Assert.Equal(@"C:\Program Files\Apps\OccipLab", rig.View.Folder);

        rig.Flow.PrimaryClicked();
        Assert.Contains(@"folder C:\Program Files\Apps\OccipLab", rig.Engine.Calls);
    }

    [Theory]
    [InlineData(@"\\server\share\OccipLab")]
    [InlineData(@"relative\folder")]
    [InlineData(@"C:\")]
    [InlineData(@"D:\Apps\OccipLab")]
    [InlineData(@"C:\Users\Someone\OccipLab")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\NUL")]
    [InlineData("C:\\Apps\\Fou\"ndry")]
    [InlineData("")]
    public void A_folder_that_is_not_acceptable_keeps_the_options_page_with_its_message_and_reaches_no_command_line(string typed)
    {
        var rig = new Rig().Detect();
        rig.Flow.LinkClicked();

        rig.Flow.PrimaryClicked(typed);

        Assert.Equal(SetupPage.Options, rig.View.Page);
        Assert.NotEqual(string.Empty, rig.View.Note);
        Assert.Equal(Folder, rig.View.Folder);
        Assert.Empty(rig.Engine.Calls);
    }

    [Fact]
    public void Back_on_the_options_page_returns_to_the_welcome_page()
    {
        var rig = new Rig().Detect();
        rig.Flow.LinkClicked();

        rig.Flow.LeftClicked();

        Assert.Equal(SetupPage.Welcome, rig.View.Page);
    }

    [Fact]
    public void The_maintenance_page_repairs_or_uninstalls_and_closes_with_exit_code_0()
    {
        var repair = new Rig().Detect("0.5.0");
        Assert.Equal(SetupPage.Maintenance, repair.View.Page);
        repair.Flow.PrimaryClicked();
        Assert.Equal([$"folder {Folder}", "plan Repair"], repair.Engine.Calls);

        var uninstall = new Rig().Detect("0.5.0");
        uninstall.Flow.SecondaryClicked();
        Assert.Equal(["plan Uninstall"], uninstall.Engine.Calls);

        var close = new Rig().Detect("0.5.0");
        close.Flow.LeftClicked();
        Assert.Equal(["quit 0"], close.Engine.Calls);
    }

    [Fact]
    public void A_repair_or_uninstall_on_the_command_line_plans_at_once_without_a_question()
    {
        var uninstall = new Rig(request: SetupRequest.Uninstall).Detect("0.5.0");
        Assert.Equal(["plan Uninstall"], uninstall.Engine.Calls);
        Assert.Equal(SetupPage.Progress, uninstall.View.Page);

        var repair = new Rig(request: SetupRequest.Repair).Detect("0.5.0");
        Assert.Equal([$"folder {Folder}", "plan Repair"], repair.Engine.Calls);
    }

    [Fact]
    public void Quiet_and_passive_installs_plan_at_once_and_a_quiet_one_never_shows_a_question()
    {
        foreach (var display in new[] { SetupDisplay.Quiet, SetupDisplay.Passive })
        {
            var rig = new Rig(display).Detect();

            Assert.Equal([$"folder {Folder}", "plan Install"], rig.Engine.Calls);
            Assert.Equal(SetupPage.Progress, rig.View.Page);
        }

        var update = new Rig(SetupDisplay.Quiet).Detect("0.4.0");
        Assert.Equal([$"folder {Folder}", "plan Update"], update.Engine.Calls);
    }

    [Fact]
    public void A_quiet_run_over_the_same_version_still_plans_and_the_engine_finds_nothing_to_do()
    {
        var rig = new Rig(SetupDisplay.Quiet).Detect("0.5.0");

        Assert.Equal(1, rig.Engine.Calls.Count(c => c.StartsWith("plan", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_newer_installed_version_shows_its_page_and_closes_with_0_but_a_quiet_run_ends_with_1638()
    {
        var interactive = new Rig().Detect("0.6.0", newer: true);
        Assert.Equal(SetupPage.NewerInstalled, interactive.View.Page);
        Assert.Empty(interactive.Engine.Calls);
        interactive.Flow.PrimaryClicked();
        Assert.Equal(["quit 0"], interactive.Engine.Calls);

        var quiet = new Rig(SetupDisplay.Quiet).Detect("0.6.0", newer: true);
        Assert.Equal(["quit 1638"], quiet.Engine.Calls);
    }

    [Fact]
    public void Cancel_on_the_welcome_page_ends_setup_with_the_user_exit_code()
    {
        var rig = new Rig().Detect();

        rig.Flow.LeftClicked();

        Assert.Equal(["quit 1602"], rig.Engine.Calls);
    }

    // ---- Apply: progress, cancel, results ----

    [Fact]
    public void Progress_events_reach_the_page_and_tell_the_window_to_redraw()
    {
        var rig = new Rig().Detect().Watch();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);

        rig.Flow.ApplyProgress(58, SetupStep.ConfiguringService);

        Assert.Equal(58, rig.View.Percent);
        Assert.Equal("Installing the service...", rig.View.StepText);
        Assert.True(rig.Changes > 0);
    }

    [Fact]
    public void Cancel_while_applying_marks_the_engine_thread_to_cancel_and_shows_the_cancelling_page()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);

        rig.Flow.LeftClicked();

        Assert.True(rig.Flow.CancelRequested);
        Assert.Equal(SetupPage.Cancelling, rig.View.Page);
        Assert.False(rig.Engine.Quit_.HasValue);
    }

    [Fact]
    public async Task A_cancelled_apply_shows_the_cancelled_page_and_exit_code_1602()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);
        rig.Flow.LeftClicked();

        await rig.Flow.AppliedAsync(unchecked((int)0x80070642), false, null);

        Assert.Equal(SetupPage.Cancelled, rig.View.Page);
        Assert.Equal(1602, rig.Flow.ExitCode);
        Assert.Empty(rig.Starter.Started);
        rig.Flow.PrimaryClicked();
        Assert.Equal(1602, rig.Engine.Quit_);
    }

    [Fact]
    public async Task A_cancel_during_planning_skips_the_apply_and_ends_cancelled()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.LeftClicked();

        rig.Flow.Planned(true, 0);
        await Task.Yield();

        Assert.DoesNotContain("apply", rig.Engine.Calls);
        Assert.Equal(SetupPage.Cancelled, rig.View.Page);
    }

    [Fact]
    public async Task A_failed_apply_shows_the_failed_page_with_the_code_and_retry_plans_again()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);

        await rig.Flow.AppliedAsync(unchecked((int)0x80070643), false, @"C:\Temp\setup.log");

        Assert.Equal(SetupPage.Failed, rig.View.Page);
        Assert.Equal("Setup could not finish (error 1603).", rig.View.Body);
        Assert.Equal(1603, rig.Flow.ExitCode);

        rig.Flow.PrimaryClicked();
        Assert.Equal(SetupPage.Progress, rig.View.Page);
        Assert.Equal(2, rig.Engine.Calls.Count(c => c == "plan Install"));
        Assert.False(rig.Flow.CancelRequested);
    }

    [Fact]
    public async Task A_failed_plan_ends_on_the_failed_page_without_an_apply()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();

        rig.Flow.Planned(false, unchecked((int)0x80004005));
        await Task.Yield();

        Assert.Equal(SetupPage.Failed, rig.View.Page);
        Assert.DoesNotContain("apply", rig.Engine.Calls);
    }

    [Fact]
    public async Task Open_the_log_opens_only_a_local_log_that_exists_and_close_ends_with_the_error_code()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);
        await rig.Flow.AppliedAsync(unchecked((int)0x80070643), false, @"C:\Temp\setup.log");

        rig.Flow.LinkClicked();
        Assert.Equal([new ProcessSpec(@"C:\Temp\setup.log", string.Empty)], rig.Starter.Started);

        rig.Flow.LeftClicked();
        Assert.Equal(1603, rig.Engine.Quit_);
    }

    [Fact]
    public async Task A_newer_version_error_from_the_msi_shows_the_newer_installed_page()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);

        await rig.Flow.AppliedAsync(unchecked((int)0x80070666), false, null);

        Assert.Equal(SetupPage.NewerInstalled, rig.View.Page);
    }

    [Fact]
    public void Closing_the_window_while_applying_is_a_cancel_and_before_that_it_ends_setup()
    {
        var applying = new Rig().Detect();
        applying.Flow.PrimaryClicked();
        applying.Flow.Planned(true, 0);
        applying.Flow.WindowClosing();
        Assert.True(applying.Flow.CancelRequested);
        Assert.False(applying.Engine.Quit_.HasValue);

        var welcome = new Rig().Detect();
        welcome.Flow.WindowClosing();
        Assert.Equal(1602, welcome.Engine.Quit_);
        Assert.True(welcome.Flow.IsClosed);
    }

    [Fact]
    public void The_engine_is_told_to_quit_once_only()
    {
        var rig = new Rig().Detect();
        var closed = 0;
        rig.Flow.CloseRequested += () => closed++;

        rig.Flow.LeftClicked();
        rig.Flow.WindowClosing();
        rig.Flow.WindowClosing();

        Assert.Equal(1, rig.Engine.Calls.Count(c => c.StartsWith("quit", StringComparison.Ordinal)));
        Assert.Equal(1, closed);
    }

    // ---- Quiet and passive end with the engine's code and nothing else ----

    [Theory]
    [InlineData(SetupDisplay.Quiet)]
    [InlineData(SetupDisplay.Passive)]
    public async Task An_unattended_success_quits_with_0_and_starts_nothing(SetupDisplay display)
    {
        var rig = new Rig(display).Detect();
        rig.Flow.Planned(true, 0);

        await rig.Flow.AppliedAsync(0, false, null);

        Assert.Equal(["folder " + Folder, "plan Install", "apply", "quit 0"], rig.Engine.Calls);
        Assert.Empty(rig.Starter.Started);
        Assert.Equal(0, rig.Status.Calls);
    }

    [Fact]
    public async Task An_unattended_failure_cancel_and_restart_quit_with_the_engines_codes()
    {
        var failed = new Rig(SetupDisplay.Quiet).Detect();
        failed.Flow.Planned(true, 0);
        await failed.Flow.AppliedAsync(unchecked((int)0x80070643), false, null);
        Assert.Equal(1603, failed.Engine.Quit_);

        var restart = new Rig(SetupDisplay.Quiet).Detect();
        restart.Flow.Planned(true, 0);
        await restart.Flow.AppliedAsync(0, true, null);
        Assert.Equal(3010, restart.Engine.Quit_);
    }

    [Fact]
    public void An_unattended_plan_that_fails_quits_with_the_failure()
    {
        var rig = new Rig(SetupDisplay.Quiet).Detect();

        rig.Flow.Planned(false, unchecked((int)0x80070005));

        Assert.Equal(5, rig.Engine.Quit_);
    }

    // ---- Files in use ----

    [Fact]
    public void An_unattended_run_answers_files_in_use_with_close_and_continue_and_shows_no_page()
    {
        var rig = new Rig(SetupDisplay.Passive).Detect("0.4.0");
        bool? answer = null;

        rig.Flow.FilesInUse(a => answer = a);

        Assert.True(answer);
        Assert.NotEqual(SetupPage.FilesInUse, rig.View.Page);
    }

    [Fact]
    public void An_interactive_run_shows_the_files_in_use_page_and_continue_answers_close_and_continue()
    {
        var rig = new Rig().Detect("0.4.0");
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);
        rig.Flow.ApplyProgress(30, SetupStep.Installing);
        bool? answer = null;

        rig.Flow.FilesInUse(a => answer = a);

        Assert.Equal(SetupPage.FilesInUse, rig.View.Page);
        Assert.Null(answer);

        rig.Flow.PrimaryClicked();
        Assert.True(answer);
        Assert.Equal(SetupPage.Progress, rig.View.Page);
        Assert.False(rig.Flow.CancelRequested);
    }

    [Fact]
    public void Cancel_on_the_files_in_use_page_answers_cancel_and_cancels_setup()
    {
        var rig = new Rig().Detect("0.4.0");
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);
        bool? answer = null;
        rig.Flow.FilesInUse(a => answer = a);

        rig.Flow.LeftClicked();

        Assert.False(answer);
        Assert.True(rig.Flow.CancelRequested);
        Assert.Equal(SetupPage.Cancelling, rig.View.Page);
    }

    [Fact]
    public void Closing_the_window_on_the_files_in_use_page_cancels_and_answers_the_engine()
    {
        var rig = new Rig().Detect("0.4.0");
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);
        bool? answer = null;
        rig.Flow.FilesInUse(a => answer = a);

        rig.Flow.WindowClosing();

        Assert.False(answer);
    }

    // ---- The finished page ----

    [Fact]
    public async Task A_good_install_starts_the_tray_as_the_user_and_runs_the_three_checks()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);

        await rig.Flow.AppliedAsync(0, false, null);

        Assert.Equal(SetupPage.Finished, rig.View.Page);
        Assert.Equal([new ProcessSpec(@"C:\Program Files\OccipLab Connector\OccipLab.Connector.Tray.exe", string.Empty)], rig.Starter.Started);
        Assert.Equal(3, rig.View.CheckRows.Count);
        Assert.All(rig.View.CheckRows, row => Assert.True(row.Ok));
        Assert.Equal("GeForce RTX 3090 found, driver 581.15", rig.View.CheckRows[2].Text);
        Assert.Equal(0, rig.Flow.ExitCode);
    }

    [Fact]
    public async Task A_good_update_starts_the_tray_again_but_a_repair_does_not()
    {
        var update = new Rig().Detect("0.4.0");
        update.Flow.PrimaryClicked();
        update.Flow.Planned(true, 0);
        await update.Flow.AppliedAsync(0, false, null);
        Assert.Single(update.Starter.Started);

        var repair = new Rig().Detect("0.5.0");
        repair.Flow.PrimaryClicked();
        repair.Flow.Planned(true, 0);
        await repair.Flow.AppliedAsync(0, false, null);
        Assert.Empty(repair.Starter.Started);
        Assert.Equal(SetupPage.Finished, repair.View.Page);
    }

    [Fact]
    public async Task A_tray_that_is_not_where_it_should_be_or_will_not_start_never_blocks_setup()
    {
        var missing = new Rig();
        missing.Existing.Clear();
        missing.Detect();
        missing.Flow.PrimaryClicked();
        missing.Flow.Planned(true, 0);
        await missing.Flow.AppliedAsync(0, false, null);
        Assert.Empty(missing.Starter.Started);
        Assert.Equal(SetupPage.Finished, missing.View.Page);

        var refused = new Rig();
        refused.Starter.StartFails = new Win32Exception("no");
        refused.Detect();
        refused.Flow.PrimaryClicked();
        refused.Flow.Planned(true, 0);
        await refused.Flow.AppliedAsync(0, false, null);
        Assert.Equal(SetupPage.Finished, refused.View.Page);
        Assert.Equal(3, refused.View.CheckRows.Count);
    }

    [Fact]
    public async Task A_missing_run_value_is_a_warning_and_the_page_still_finishes()
    {
        var rig = new Rig(runKey: false, status: null);
        rig.Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);
        await rig.Flow.AppliedAsync(0, false, null);

        Assert.Equal(SetupPage.Finished, rig.View.Page);
        Assert.Equal("Does not start with Windows", rig.View.CheckRows[1].Text);
    }

    [Fact]
    public async Task Start_it_runs_sc_exe_start_with_the_administrator_verb_then_checks_again()
    {
        var statuses = new FakeStatusSource(null, Statuses.Answer(Statuses.Gpu()));
        var starter = new FakeStarter();
        var view = new SetupViewModel();
        var flow = new SetupFlow(
            view,
            new SetupMode(SetupDisplay.Full, SetupRequest.Install),
            new FakeEngine(),
            new FinishChecker(statuses, new FakeRunKey(true), attempts: 1, delay: (_, _) => Task.CompletedTask),
            starter,
            _ => false,
            @"C:\Windows\System32");
        flow.Detected(new SetupStart(null, "0.5.0", false, false, false, Folder));
        flow.PrimaryClicked();
        flow.Planned(true, 0);
        await flow.AppliedAsync(0, false, null);
        Assert.False(view.CheckRows[0].Ok);
        Assert.Equal("Start it", view.CheckRows[0].Fix);

        await flow.StartServiceAsync(CancellationToken.None);

        Assert.Equal([new ProcessSpec(@"C:\Windows\System32\sc.exe", "start OccipLabConnector", Elevate: true)], starter.Ran);
        Assert.True(view.CheckRows[0].Ok);
    }

    [Fact]
    public async Task A_refused_administrator_prompt_leaves_the_row_as_it_is_and_never_throws()
    {
        var starter = new FakeStarter { RunFails = new Win32Exception(1223) };
        var view = new SetupViewModel();
        var flow = new SetupFlow(
            view,
            new SetupMode(SetupDisplay.Full, SetupRequest.Install),
            new FakeEngine(),
            new FinishChecker(new FakeStatusSource((StatusDto?)null), new FakeRunKey(true), attempts: 1, delay: (_, _) => Task.CompletedTask),
            starter,
            _ => false,
            @"C:\Windows\System32");
        flow.Detected(new SetupStart(null, "0.5.0", false, false, false, Folder));
        flow.PrimaryClicked();
        flow.Planned(true, 0);
        await flow.AppliedAsync(0, false, null);

        await flow.StartServiceAsync(CancellationToken.None);

        Assert.False(view.CheckRows[0].Ok);
        Assert.Single(starter.Ran);
    }

    [Fact]
    public async Task Start_it_does_nothing_away_from_the_finished_page()
    {
        var rig = new Rig().Detect();

        await rig.Flow.StartServiceAsync(CancellationToken.None);

        Assert.Empty(rig.Starter.Ran);
    }

    [Fact]
    public async Task Pair_this_computer_starts_the_tray_with_pair_and_closes_setup_with_0()
    {
        var rig = new Rig().Detect();
        rig.Flow.PrimaryClicked();
        rig.Flow.Planned(true, 0);
        await rig.Flow.AppliedAsync(0, false, null);
        rig.Starter.Started.Clear();

        rig.Flow.PrimaryClicked();

        Assert.Equal([new ProcessSpec(@"C:\Program Files\OccipLab Connector\OccipLab.Connector.Tray.exe", "--pair")], rig.Starter.Started);
        Assert.Equal(0, rig.Engine.Quit_);
        Assert.True(rig.Flow.IsClosed);
    }

    [Fact]
    public async Task A_good_uninstall_shows_the_removed_page_starts_nothing_and_close_ends_with_0()
    {
        var rig = new Rig(request: SetupRequest.Uninstall).Detect("0.5.0");
        rig.Flow.Planned(true, 0);

        await rig.Flow.AppliedAsync(0, false, null);

        Assert.Equal(SetupPage.Removed, rig.View.Page);
        Assert.Empty(rig.Starter.Started);
        Assert.Equal(0, rig.Status.Calls);
        rig.Flow.PrimaryClicked();
        Assert.Equal(0, rig.Engine.Quit_);
    }
}
