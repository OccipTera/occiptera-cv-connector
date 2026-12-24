using OccipLab.Connector.Presentation.Setup;
using WixToolset.BootstrapperApplicationApi;

namespace OccipLab.Connector.Setup.Tests;

/// <summary>How the engine's enumerations and the command line become the setup program's own decisions.</summary>
public sealed class WixMappingTests
{
    [Theory]
    [InlineData(Display.Full, SetupDisplay.Full)]
    [InlineData(Display.Passive, SetupDisplay.Passive)]
    [InlineData(Display.None, SetupDisplay.Quiet)]
    [InlineData(Display.Embedded, SetupDisplay.Quiet)]
    [InlineData(Display.Unknown, SetupDisplay.Quiet)]
    public void The_display_level_of_the_command_line_decides_how_much_window_there_is(Display engine, SetupDisplay expected)
    {
        Assert.Equal(expected, WixMapping.Display(engine));
    }

    [Theory]
    [InlineData(LaunchAction.Install, SetupRequest.Install)]
    [InlineData(LaunchAction.Modify, SetupRequest.Install)]
    [InlineData(LaunchAction.Repair, SetupRequest.Repair)]
    [InlineData(LaunchAction.Uninstall, SetupRequest.Uninstall)]
    [InlineData(LaunchAction.Help, SetupRequest.Help)]
    public void The_command_line_action_becomes_the_request(LaunchAction engine, SetupRequest expected)
    {
        Assert.Equal(expected, WixMapping.Request(engine));
    }

    [Theory]
    [InlineData(SetupOperation.Install, LaunchAction.Install)]
    [InlineData(SetupOperation.Update, LaunchAction.Install)]
    [InlineData(SetupOperation.Repair, LaunchAction.Repair)]
    [InlineData(SetupOperation.Uninstall, LaunchAction.Uninstall)]
    public void The_operation_on_the_page_becomes_the_engine_action(SetupOperation operation, LaunchAction expected)
    {
        Assert.Equal(expected, WixMapping.Action(operation));
    }

    [Fact]
    public void Only_the_full_interface_asks_questions_and_only_quiet_shows_nothing()
    {
        Assert.False(new SetupMode(SetupDisplay.Full, SetupRequest.Install).Unattended);
        Assert.True(new SetupMode(SetupDisplay.Passive, SetupRequest.Install).Unattended);
        Assert.True(new SetupMode(SetupDisplay.Quiet, SetupRequest.Install).Unattended);
        Assert.True(new SetupMode(SetupDisplay.Passive, SetupRequest.Install).ShowsWindow);
        Assert.False(new SetupMode(SetupDisplay.Quiet, SetupRequest.Install).ShowsWindow);
    }
}

public sealed class DetectionTrackerTests
{
    private const string Folder = @"C:\Program Files\OccipLab Connector";

    private static readonly SetupMode Interactive = new(SetupDisplay.Full, SetupRequest.Install);

    [Fact]
    public void Nothing_detected_is_a_first_install()
    {
        var start = new DetectionTracker("0.5.0").Build(Interactive, Folder);

        Assert.Null(start.InstalledVersion);
        Assert.Equal("0.5.0", start.ThisVersion);
        Assert.False(start.IsNewerInstalled);
        Assert.Equal(Folder, start.DefaultFolder);
    }

    [Fact]
    public void A_newer_version_is_not_refused_when_that_newer_setup_is_removing_this_one()
    {
        var tracker = new DetectionTracker("0.0.1");
        tracker.RemovedByUpgrade();
        tracker.RelatedVersion("0.1.0");

        Assert.False(tracker.Build(new SetupMode(SetupDisplay.Quiet, SetupRequest.Uninstall), Folder).IsNewerInstalled);
    }

    [Fact]
    public void A_newer_version_is_still_reported_when_nothing_is_removing_this_setup()
    {
        var tracker = new DetectionTracker("0.0.1");
        tracker.RelatedVersion("0.1.0");

        Assert.True(tracker.Build(new SetupMode(SetupDisplay.Quiet, SetupRequest.Uninstall), Folder).IsNewerInstalled);
    }

    [Fact]
    public void An_older_bundle_or_msi_is_an_update_and_the_highest_older_one_is_named()
    {
        var tracker = new DetectionTracker("0.5.0");
        tracker.RelatedVersion("0.3.0");
        tracker.RelatedVersion("0.4.2");
        tracker.RelatedVersion("0.4.10");

        var start = tracker.Build(Interactive, Folder);

        Assert.Equal("0.4.10", start.InstalledVersion);
        Assert.False(start.IsNewerInstalled);
    }

    [Fact]
    public void A_newer_one_is_reported_with_its_version()
    {
        var tracker = new DetectionTracker("0.5.0");
        tracker.RelatedVersion("0.4.0");
        tracker.RelatedVersion("0.6.0");

        var start = tracker.Build(Interactive, Folder);

        Assert.True(start.IsNewerInstalled);
        Assert.Equal("0.6.0", start.InstalledVersion);
    }

    [Fact]
    public void This_package_present_is_the_same_version_which_is_maintenance()
    {
        var tracker = new DetectionTracker("0.5.0");
        tracker.PackagePresent();

        Assert.Equal("0.5.0", tracker.Build(Interactive, Folder).InstalledVersion);
    }

    [Fact]
    public void An_equal_related_version_counts_as_the_same_version_and_a_dev_suffix_does_not_matter()
    {
        var tracker = new DetectionTracker("0.5.0");
        tracker.RelatedVersion("0.5.0-dev");

        Assert.Equal("0.5.0", tracker.Build(Interactive, Folder).InstalledVersion);
    }

    [Fact]
    public void Versions_that_are_not_versions_are_ignored()
    {
        var tracker = new DetectionTracker("0.5.0");
        tracker.RelatedVersion(string.Empty);
        tracker.RelatedVersion(null);
        tracker.RelatedVersion("banana");

        Assert.Null(tracker.Build(Interactive, Folder).InstalledVersion);
    }

    [Fact]
    public void The_command_line_request_is_carried_into_the_start()
    {
        var tracker = new DetectionTracker("0.5.0");
        tracker.PackagePresent();

        var uninstall = tracker.Build(new SetupMode(SetupDisplay.Full, SetupRequest.Uninstall), Folder);
        var repair = tracker.Build(new SetupMode(SetupDisplay.Full, SetupRequest.Repair), Folder);

        Assert.True(uninstall.IsUninstallRequest);
        Assert.False(uninstall.IsRepairRequest);
        Assert.True(repair.IsRepairRequest);
    }

    [Theory]
    [InlineData("0.4.0", "0.5.0", -1)]
    [InlineData("0.5.0", "0.5.0", 0)]
    [InlineData("0.10.0", "0.9.0", 1)]
    [InlineData("1.2", "1.2.0", 0)]
    [InlineData("1.2.3-dev", "1.2.3", 0)]
    public void Versions_compare_by_number(string left, string right, int expectedSign)
    {
        Assert.Equal(expectedSign, Math.Sign(SetupVersion.Compare(left, right)!.Value));
    }
}

/// <summary>The engine's results become the numbers on the failed page and the process's exit code.</summary>
public sealed class SetupOutcomeTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(unchecked((int)0x80070643), 1603)]
    [InlineData(unchecked((int)0x80070642), 1602)]
    [InlineData(unchecked((int)0x80070666), 1638)]
    [InlineData(unchecked((int)0x80004005), 1603)]
    [InlineData(unchecked((int)0x8004C0F1), 1603)]
    public void A_win32_hresult_gives_its_code_and_any_other_failure_gives_1603(int hresult, int expected)
    {
        Assert.Equal(expected, SetupOutcome.ErrorCode(hresult));
    }

    [Fact]
    public void A_cancel_is_the_persons_the_engines_abort_or_the_installers_user_exit()
    {
        Assert.True(SetupOutcome.IsCancel(0, cancelRequested: true));
        Assert.True(SetupOutcome.IsCancel(unchecked((int)0x80004004), cancelRequested: false));
        Assert.True(SetupOutcome.IsCancel(unchecked((int)0x80070642), cancelRequested: false));
        Assert.False(SetupOutcome.IsCancel(unchecked((int)0x80070643), cancelRequested: false));
        Assert.False(SetupOutcome.IsCancel(0, cancelRequested: false));
    }

    [Fact]
    public void The_result_carries_the_code_the_cancel_flag_and_the_log()
    {
        Assert.Equal(new SetupResult(0, false, "a.log"), SetupOutcome.Result(0, false, "a.log"));
        Assert.Equal(new SetupResult(1603, false, null), SetupOutcome.Result(unchecked((int)0x80070643), false, null));
        Assert.Equal(new SetupResult(1602, true, null), SetupOutcome.Result(0, true, null));
        Assert.Equal(new SetupResult(1638, false, null), SetupOutcome.Result(unchecked((int)0x80070666), false, null));
    }

    [Fact]
    public void The_exit_code_is_the_engines_and_3010_when_windows_must_restart()
    {
        Assert.Equal(0, SetupOutcome.ExitCode(new SetupResult(0, false, null), restartRequired: false));
        Assert.Equal(3010, SetupOutcome.ExitCode(new SetupResult(0, false, null), restartRequired: true));
        Assert.Equal(1603, SetupOutcome.ExitCode(new SetupResult(1603, false, null), restartRequired: true));
        Assert.Equal(1602, SetupOutcome.ExitCode(new SetupResult(1602, true, null), restartRequired: false));
    }
}

public sealed class StepTrackerTests
{
    [Fact]
    public void Setup_starts_preparing_and_executing_the_package_is_installing()
    {
        var steps = new StepTracker(SetupOperation.Install);
        Assert.Equal(SetupStep.Preparing, steps.Current);

        steps.Caching();
        Assert.Equal(SetupStep.Preparing, steps.Current);

        steps.Executing();
        Assert.Equal(SetupStep.Installing, steps.Current);
    }

    [Fact]
    public void Executing_an_uninstall_is_removing()
    {
        var steps = new StepTracker(SetupOperation.Uninstall);
        steps.Executing();

        Assert.Equal(SetupStep.Removing, steps.Current);
    }

    [Theory]
    [InlineData("Action 11:20:31: InstallFiles. Copying new files", SetupStep.Installing)]
    [InlineData("Action start 11:20:33: InstallConnector.", SetupStep.ConfiguringService)]
    [InlineData("Action start 11:20:33: UninstallConnectorAndData.", SetupStep.ConfiguringService)]
    [InlineData("Action start 11:20:34: RemoveFiles.", SetupStep.Removing)]
    [InlineData("Action start 11:20:35: InstallFinalize.", SetupStep.Finishing)]
    public void The_msis_own_action_names_move_the_step(string message, SetupStep expected)
    {
        var steps = new StepTracker(SetupOperation.Install);
        steps.Message(message);

        Assert.Equal(expected, steps.Current);
    }

    [Fact]
    public void A_message_that_names_none_of_our_actions_leaves_the_step_alone()
    {
        var steps = new StepTracker(SetupOperation.Install);
        steps.Executing();
        steps.Message("Action start 11:20:31: CostFinalize.");
        steps.Message(null);
        steps.Message(string.Empty);

        Assert.Equal(SetupStep.Installing, steps.Current);
    }
}

public sealed class InstallFolderRuleTests
{
    private static readonly string[] Roots = [@"C:\Program Files"];

    [Theory]
    [InlineData(@"C:\Program Files\OccipLab Connector", @"C:\Program Files\OccipLab Connector")]
    [InlineData(@"  C:\Program Files\Apps\OccipLab\  ", @"C:\Program Files\Apps\OccipLab")]
    [InlineData("C:/Program Files/OccipLab", @"C:\Program Files\OccipLab")]
    [InlineData(@"c:\program files\OccipLab", @"c:\program files\OccipLab")]
    public void A_full_local_folder_is_accepted_without_a_trailing_separator(string typed, string expected)
    {
        Assert.Equal(expected, InstallFolderRule.Normalize(typed, Roots));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"C:\")]
    [InlineData(@"C:")]
    [InlineData(@"OccipLab")]
    [InlineData(@"..\OccipLab")]
    [InlineData(@"\\server\share\OccipLab")]
    [InlineData(@"\\?\C:\OccipLab")]
    [InlineData(@"C:\Apps\..\OccipLab")]
    [InlineData(@"C:\Apps\.\OccipLab")]
    [InlineData(@"C:\Apps\\OccipLab")]
    [InlineData("C:\\Apps\\Fou\"ndry")]
    [InlineData(@"C:\Apps\Fou;ndry")]
    [InlineData(@"C:\Apps\Fou[ndry]")]
    [InlineData(@"C:\Apps\%TEMP%")]
    [InlineData(@"C:\Apps\Fou*ndry")]
    [InlineData(@"C:\Apps\OccipLab.")]
    [InlineData(@"C:\Apps\C:\OccipLab")]
    [InlineData(@"1:\OccipLab")]
    public void Anything_else_is_refused(string? typed)
    {
        Assert.Null(InstallFolderRule.Normalize(typed, Roots));
    }

    [Fact]
    public void A_folder_longer_than_the_limit_is_refused()
    {
        Assert.Null(InstallFolderRule.Normalize(@"C:\Program Files\" + new string('a', InstallFolderRule.MaxLength), Roots));
    }
}

public sealed class LaunchesTests
{
    [Fact]
    public void The_tray_is_started_from_the_install_folder_with_no_argument_or_with_pair()
    {
        Assert.Equal(new ProcessSpec(@"C:\Apps\OccipLab\OccipLab.Connector.Tray.exe", string.Empty), SetupLaunches.Tray(@"C:\Apps\OccipLab", pair: false));
        Assert.Equal(new ProcessSpec(@"C:\Apps\OccipLab\OccipLab.Connector.Tray.exe", "--pair"), SetupLaunches.Tray(@"C:\Apps\OccipLab", pair: true));
    }

    [Fact]
    public void Start_it_is_sc_exe_from_the_system_folder_with_the_administrator_verb_and_fixed_arguments()
    {
        Assert.Equal(
            new ProcessSpec(@"C:\Windows\System32\sc.exe", "start OccipLabConnector", Elevate: true),
            SetupLaunches.StartService(@"C:\Windows\System32"));
    }

    [Fact]
    public void Only_a_local_existing_log_file_is_opened()
    {
        Assert.Equal(new ProcessSpec(@"C:\Temp\setup.log", string.Empty), SetupLaunches.OpenLog(@"C:\Temp\setup.log", _ => true));
        Assert.Null(SetupLaunches.OpenLog(@"C:\Temp\setup.log", _ => false));
        Assert.Null(SetupLaunches.OpenLog(@"\\server\share\setup.log", _ => true));
        Assert.Null(SetupLaunches.OpenLog(@"C:\Temp\setup.exe", _ => true));
        Assert.Null(SetupLaunches.OpenLog(@"setup.log", _ => true));
        Assert.Null(SetupLaunches.OpenLog(null, _ => true));
        Assert.Null(SetupLaunches.OpenLog(" ", _ => true));
    }
}

public sealed class SetupThemeTests
{
    [Fact]
    public void Windows_apps_use_light_unless_the_value_is_zero()
    {
        Assert.False(SetupTheme.IsLight(0));
        Assert.True(SetupTheme.IsLight(1));
        Assert.True(SetupTheme.IsLight(null));
        Assert.True(SetupTheme.IsLight("0"));
    }
}

public sealed class SetupUsageTests
{
    [Theory]
    [InlineData("/quiet")]
    [InlineData("/passive")]
    [InlineData("/repair")]
    [InlineData("/uninstall")]
    [InlineData("/log")]
    public void The_help_names_every_switch_setup_honours(string option)
    {
        Assert.Contains(option, SetupUsage.Text, StringComparison.Ordinal);
    }
}
