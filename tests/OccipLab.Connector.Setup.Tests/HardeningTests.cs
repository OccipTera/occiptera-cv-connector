using System.ComponentModel;
using System.Runtime.InteropServices;
using OccipLab.Connector.Presentation.Setup;
using WixToolset.BootstrapperApplicationApi;

namespace OccipLab.Connector.Setup.Tests;

internal sealed class HResultFailure(int hresult) : ExternalException("an engine failure", hresult);

internal sealed class ThrowingEngine(Exception failure) : IEngineApi
{
    public List<string> Calls { get; } = [];

    public void Detect()
    {
        Calls.Add("detect");
        throw failure;
    }

    public void Plan(SetupOperation operation)
    {
        Calls.Add("plan " + operation);
        throw failure;
    }

    public void Apply(IntPtr windowHandle)
    {
        Calls.Add("apply");
        throw failure;
    }
}

/// <summary>An engine call that throws is logged and routed to the flow as the failure of its phase, so nothing waits for an event that will not come.</summary>
public sealed class EngineCallsTests
{
    private sealed class Routes
    {
        public List<string> Log { get; } = [];

        public List<string> Failures { get; } = [];
    }

    private static readonly IntPtr Desktop = new(0x1234);

    private static (EngineCalls Calls, Routes Routes, ThrowingEngine Engine) Make(Exception failure, Action<string>? onLog = null)
    {
        var routes = new Routes();
        var engine = new ThrowingEngine(failure);
        var calls = new EngineCalls(
            engine,
            message =>
            {
                routes.Log.Add(message);
                onLog?.Invoke(message);
            },
            hr => routes.Failures.Add($"detect {hr}"),
            hr => routes.Failures.Add($"plan {hr}"),
            hr => routes.Failures.Add($"apply {hr}"),
            () => Desktop);
        return (calls, routes, engine);
    }

    [Fact]
    public void A_detect_that_throws_is_logged_and_routed_as_the_detect_failure()
    {
        var (calls, routes, _) = Make(new HResultFailure(unchecked((int)0x80070005)));

        Assert.False(calls.Detect());

        Assert.Equal([$"detect {unchecked((int)0x80070005)}"], routes.Failures);
        Assert.Single(routes.Log);
        Assert.Contains("detect", routes.Log[0], StringComparison.Ordinal);
        Assert.Contains("80070005", routes.Log[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_plan_and_an_apply_that_throw_are_routed_to_their_own_failure()
    {
        var (calls, routes, engine) = Make(new InvalidOperationException("pipe closed"));

        Assert.False(calls.Plan(SetupOperation.Update));
        Assert.False(calls.Apply(IntPtr.Zero));

        Assert.Equal(["plan Update", "apply"], engine.Calls);
        Assert.Equal([$"plan {unchecked((int)0x80004005)}", $"apply {unchecked((int)0x80004005)}"], routes.Failures);
    }

    [Fact]
    public async Task The_worker_thread_forms_swallow_the_exception_the_same_way()
    {
        var (calls, routes, _) = Make(new Win32Exception(5));

        await calls.DetectAsync();
        await calls.PlanAsync(SetupOperation.Install);
        await calls.ApplyAsync(IntPtr.Zero);

        Assert.Equal(3, routes.Failures.Count);
    }

    [Fact]
    public void A_route_that_itself_throws_does_not_escape()
    {
        var engine = new ThrowingEngine(new InvalidOperationException("x"));
        var calls = new EngineCalls(engine, _ => throw new IOException("log"), _ => throw new IOException("route"), _ => { }, _ => { }, () => Desktop);

        Assert.False(calls.Detect());
    }

    [Fact]
    public void A_phase_that_does_not_throw_reports_nothing()
    {
        var failures = new List<int>();
        var calls = new EngineCalls(new QuietEngine(), _ => { }, failures.Add, failures.Add, failures.Add, () => Desktop);

        Assert.True(calls.Detect());
        Assert.True(calls.Plan(SetupOperation.Install));
        Assert.True(calls.Apply(IntPtr.Zero));
        Assert.Empty(failures);
    }

    [Theory]
    [InlineData(unchecked((int)0x80070643), unchecked((int)0x80070643))]
    [InlineData(unchecked((int)0x80004005), unchecked((int)0x80004005))]
    public void The_hresult_of_a_com_failure_is_kept(int hresult, int expected)
    {
        Assert.Equal(expected, EngineCalls.HResultOf(new HResultFailure(hresult)));
    }

    [Fact]
    public void An_exception_without_a_failure_hresult_is_e_fail()
    {
        Assert.Equal(unchecked((int)0x80004005), EngineCalls.HResultOf(new NotSupportedException("x")));
    }

    private sealed class RecordingEngine : IEngineApi
    {
        public List<IntPtr> Parents { get; } = [];

        public void Detect() { }

        public void Plan(SetupOperation operation) { }

        public void Apply(IntPtr windowHandle) => Parents.Add(windowHandle);
    }

    private static EngineCalls Recording(RecordingEngine engine, Func<IntPtr> fallback, List<int>? applyFailures = null, List<string>? log = null) =>
        new(engine, m => log?.Add(m), _ => { }, _ => { }, hr => applyFailures?.Add(hr), fallback);

    [Fact]
    public void Apply_with_no_window_passes_the_fallback_parent()
    {
        var engine = new RecordingEngine();
        var log = new List<string>();

        Assert.True(Recording(engine, () => Desktop, log: log).Apply(IntPtr.Zero));

        Assert.Equal([Desktop], engine.Parents);
        Assert.Contains(log, m => m.Contains("0x1234", StringComparison.Ordinal) && m.Contains("fallback", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_with_a_window_passes_that_window()
    {
        var engine = new RecordingEngine();
        var window = new IntPtr(0xABCD);

        Assert.True(Recording(engine, () => throw new InvalidOperationException("not used")).Apply(window));

        Assert.Equal([window], engine.Parents);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xABCD)]
    public async Task The_engine_never_sees_a_zero_parent(long handle)
    {
        var engine = new RecordingEngine();
        var calls = Recording(engine, () => Desktop);

        calls.Apply(new IntPtr(handle));
        await calls.ApplyAsync(new IntPtr(handle));

        Assert.Equal(2, engine.Parents.Count);
        Assert.DoesNotContain(IntPtr.Zero, engine.Parents);
    }

    [Fact]
    public void A_fallback_that_gives_zero_fails_the_apply_without_calling_the_engine()
    {
        var engine = new RecordingEngine();
        var failures = new List<int>();

        Assert.False(Recording(engine, () => IntPtr.Zero, failures).Apply(IntPtr.Zero));

        Assert.Empty(engine.Parents);
        Assert.Equal([unchecked((int)0x80070057)], failures);
    }

    [Fact]
    public void A_fallback_that_throws_fails_the_apply_without_calling_the_engine()
    {
        var engine = new RecordingEngine();
        var failures = new List<int>();

        Assert.False(Recording(engine, () => throw new InvalidOperationException("no desktop"), failures).Apply(IntPtr.Zero));

        Assert.Empty(engine.Parents);
        Assert.Equal([unchecked((int)0x80070057)], failures);
    }

    [Fact]
    public void The_desktop_window_wrapper_returns_a_real_handle()
    {
        Assert.NotEqual(IntPtr.Zero, NativeWindows.DesktopWindow());
    }

    private sealed class QuietEngine : IEngineApi
    {
        public void Detect()
        {
        }

        public void Plan(SetupOperation operation)
        {
        }

        public void Apply(IntPtr windowHandle)
        {
        }
    }
}

public sealed class UnsupportedActionTests
{
    [Theory]
    [InlineData(LaunchAction.Layout)]
    [InlineData(LaunchAction.Cache)]
    [InlineData(LaunchAction.UpdateReplace)]
    [InlineData(LaunchAction.Unknown)]
    public void Layout_cache_and_package_update_actions_are_not_offered_and_never_become_an_install(LaunchAction action)
    {
        Assert.Equal(SetupRequest.Unsupported, WixMapping.Request(action));
    }

    [Fact]
    public void Only_install_and_modify_are_an_install()
    {
        Assert.Equal(SetupRequest.Install, WixMapping.Request(LaunchAction.Install));
        Assert.Equal(SetupRequest.Install, WixMapping.Request(LaunchAction.Modify));
    }

    [Fact]
    public void The_exit_code_for_an_action_that_is_not_offered_is_windows_installers_invalid_command_line()
    {
        Assert.Equal(1639, SetupOutcome.InvalidCommandLine);
    }
}

public sealed class FolderInProgramFilesTests
{
    private static readonly string[] Roots = [@"C:\Program Files"];
    private static readonly string[] TwoRoots = [@"C:\Program Files", @"C:\Program Files (x86)"];

    [Theory]
    [InlineData(@"C:\Program Files\OccipLab")]
    [InlineData(@"c:\PROGRAM FILES\Deep\Er\OccipLab")]
    public void A_folder_inside_program_files_is_accepted_whatever_its_case(string folder)
    {
        Assert.NotNull(InstallFolderRule.Normalize(folder, Roots));
    }

    [Theory]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\")]
    [InlineData(@"C:\Program FilesX\OccipLab")]
    [InlineData(@"C:\Program Files (x86)\OccipLab")]
    [InlineData(@"C:\Users\Someone\OccipLab")]
    [InlineData(@"D:\Program Files\OccipLab")]
    [InlineData(@"C:\ProgramData\OccipLab")]
    public void A_folder_outside_program_files_or_program_files_itself_is_refused(string folder)
    {
        Assert.Null(InstallFolderRule.Normalize(folder, Roots));
    }

    [Fact]
    public void Every_allowed_root_counts()
    {
        Assert.NotNull(InstallFolderRule.Normalize(@"C:\Program Files (x86)\OccipLab", TwoRoots));
    }

    [Fact]
    public void No_allowed_root_refuses_everything()
    {
        Assert.Null(InstallFolderRule.Normalize(@"C:\Program Files\OccipLab", []));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("Aux.txt")]
    [InlineData("COM1")]
    [InlineData("lpt9")]
    public void A_reserved_device_name_anywhere_in_the_path_is_refused(string name)
    {
        Assert.Null(InstallFolderRule.Normalize($@"C:\Program Files\{name}", Roots));
        Assert.Null(InstallFolderRule.Normalize($@"C:\Program Files\{name}\OccipLab", Roots));
    }

    [Fact]
    public void A_name_that_only_starts_like_a_device_is_fine()
    {
        Assert.NotNull(InstallFolderRule.Normalize(@"C:\Program Files\Console\COM10", Roots));
    }

    [Fact]
    public void The_program_files_roots_of_this_machine_are_not_empty_and_have_no_trailing_separator()
    {
        var roots = InstallFolderRule.ProgramFilesRoots();

        Assert.NotEmpty(roots);
        Assert.All(roots, root => Assert.False(root.EndsWith('\\')));
    }
}

public sealed class InstalledFolderTests
{
    private static readonly string[] Roots = [@"C:\Program Files"];

    [Theory]
    [InlineData("\"C:\\Program Files\\My Apps\\OccipLab\\OccipLab.Connector.Tray.exe\"", @"C:\Program Files\My Apps\OccipLab")]
    [InlineData("\"C:\\Program Files\\OccipLab Connector\\OccipLab.Connector.Tray.exe\" --open", @"C:\Program Files\OccipLab Connector")]
    [InlineData(@"C:\Program Files\OccipLab\OccipLab.Connector.Tray.exe", @"C:\Program Files\OccipLab")]
    [InlineData("\"c:\\program files\\OccipLab\\occiplab.connector.tray.exe\"", @"c:\program files\OccipLab")]
    public void The_folder_is_the_directory_of_the_trays_run_value(string runValue, string expected)
    {
        Assert.Equal(expected, InstallFolderRule.FromTrayCommand(runValue, Roots));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\"C:\\Program Files\\OccipLab\\Other.exe\"")]
    [InlineData("\"C:\\Users\\Someone\\OccipLab.Connector.Tray.exe\"")]
    [InlineData("\"\\\\server\\share\\OccipLab.Connector.Tray.exe\"")]
    [InlineData("OccipLab.Connector.Tray.exe")]
    public void A_value_that_is_missing_names_another_program_or_lies_outside_program_files_gives_nothing(string? runValue)
    {
        Assert.Null(InstallFolderRule.FromTrayCommand(runValue, Roots));
    }
}

/// <summary>The flow's new routes: a failed detect, the installed folder kept by an update or a repair, and a result that cannot be shown.</summary>
public sealed class FlowHardeningTests
{
    private const string Custom = @"C:\Program Files\My Apps\OccipLab";
    private static readonly string[] Roots = [@"C:\Program Files"];

    private static (SetupFlow Flow, FakeEngine Engine, FakeStarter Starter, List<string> Log) Make(
        SetupDisplay display = SetupDisplay.Full,
        SetupRequest request = SetupRequest.Install,
        string? installedTray = null,
        HashSet<string>? existing = null,
        FakeStarter? starter = null)
    {
        var engine = new FakeEngine();
        starter ??= new FakeStarter();
        var log = new List<string>();
        var flow = new SetupFlow(
            new SetupViewModel(),
            new SetupMode(display, request),
            engine,
            new FinishChecker(new FakeStatusSource(Statuses.Answer(Statuses.Gpu())), new FakeRunKey(true), delay: (_, _) => Task.CompletedTask),
            starter,
            path => existing?.Contains(path) ?? false,
            @"C:\Windows\System32",
            Roots,
            () => installedTray,
            log.Add);
        return (flow, engine, starter, log);
    }

    private static SetupStart Start(string? installed) =>
        new(installed, "0.5.0", false, false, false, @"C:\Program Files\OccipLab Connector");

    [Fact]
    public void An_update_keeps_the_folder_the_connector_is_installed_in_and_hands_it_to_the_msi()
    {
        var (flow, engine, _, _) = Make(installedTray: $"\"{Custom}\\OccipLab.Connector.Tray.exe\"");

        flow.Detected(Start("0.4.0"));
        Assert.Equal(Custom, flow.View.Folder);
        flow.PrimaryClicked();

        Assert.Equal([$"folder {Custom}", "plan Update"], engine.Calls);
    }

    [Fact]
    public void A_repair_and_a_quiet_update_keep_it_too()
    {
        var repair = Make(installedTray: $"\"{Custom}\\OccipLab.Connector.Tray.exe\"");
        repair.Flow.Detected(Start("0.5.0"));
        repair.Flow.PrimaryClicked();
        Assert.Equal([$"folder {Custom}", "plan Repair"], repair.Engine.Calls);

        var quiet = Make(SetupDisplay.Quiet, installedTray: $"\"{Custom}\\OccipLab.Connector.Tray.exe\"");
        quiet.Flow.Detected(Start("0.4.0"));
        Assert.Equal([$"folder {Custom}", "plan Update"], quiet.Engine.Calls);
    }

    [Fact]
    public async Task The_tray_after_an_update_is_started_from_the_kept_folder()
    {
        var existing = new HashSet<string> { $@"{Custom}\OccipLab.Connector.Tray.exe" };
        var (flow, _, starter, _) = Make(installedTray: $"\"{Custom}\\OccipLab.Connector.Tray.exe\"", existing: existing);
        flow.Detected(Start("0.4.0"));
        flow.PrimaryClicked();
        flow.Planned(true, 0);

        await flow.AppliedAsync(0, false, null);

        Assert.Equal([new ProcessSpec($@"{Custom}\OccipLab.Connector.Tray.exe", string.Empty)], starter.Started);
    }

    [Fact]
    public void A_first_install_ignores_a_leftover_run_value_and_an_unusable_one_falls_back_to_the_default()
    {
        var first = Make(installedTray: $"\"{Custom}\\OccipLab.Connector.Tray.exe\"");
        first.Flow.Detected(Start(null));
        Assert.Equal(@"C:\Program Files\OccipLab Connector", first.Flow.View.Folder);

        var outside = Make(installedTray: "\"C:\\Users\\Someone\\OccipLab.Connector.Tray.exe\"");
        outside.Flow.Detected(Start("0.4.0"));
        Assert.Equal(@"C:\Program Files\OccipLab Connector", outside.Flow.View.Folder);
    }

    [Fact]
    public void A_detect_that_failed_ends_an_unattended_run_with_the_error_and_shows_the_failed_page_with_a_window()
    {
        var quiet = Make(SetupDisplay.Quiet);
        quiet.Flow.DetectFailed(Start(null), unchecked((int)0x80070005), null);
        Assert.Equal(5, quiet.Engine.Quit_);

        var window = Make();
        window.Flow.DetectFailed(Start(null), unchecked((int)0x80070643), @"C:\Temp\setup.log");
        Assert.Equal(SetupPage.Failed, window.Flow.View.Page);
        Assert.Equal("Setup could not finish (error 1603).", window.Flow.View.Body);
        Assert.False(window.Engine.Quit_.HasValue);
        window.Flow.LeftClicked();
        Assert.Equal(1603, window.Engine.Quit_);
    }

    [Fact]
    public async Task A_result_that_cannot_be_shown_is_logged_and_ends_setup_with_an_error_instead_of_being_lost()
    {
        var starter = new FakeStarter { StartFails = new NotSupportedException("no shell") };
        var existing = new HashSet<string> { @"C:\Program Files\OccipLab Connector\OccipLab.Connector.Tray.exe" };
        var (flow, engine, _, log) = Make(starter: starter, existing: existing);
        flow.Detected(Start(null));
        flow.PrimaryClicked();
        flow.Planned(true, 0);

        await flow.AppliedSafeAsync(0, false, null);

        Assert.Equal(1603, engine.Quit_);
        Assert.Contains(log, line => line.Contains("no shell", StringComparison.Ordinal));
    }
}
