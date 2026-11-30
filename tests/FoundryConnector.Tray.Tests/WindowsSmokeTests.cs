using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FoundryConnector.Ipc;
using FoundryConnector.Tray.Controls;
using FoundryConnector.Tray.Flyout;
using FoundryConnector.Tray.Theming;
using FoundryConnector.Tray.Windows;

namespace FoundryConnector.Tray.Tests;

/// <summary>
/// The XAML loads: the theme dictionaries and control styles resolve, every window builds in both themes, the flyout draws every state, and a theme
/// swap reaches the brushes. WPF allows one application per process, so this runs as one test on its own thread. What the windows look like is
/// checked by hand against the mocks.
/// </summary>
public sealed class WindowsSmokeTests
{
    private sealed class MemoryStore(ThemePreference start) : IThemeStore
    {
        public ThemePreference Value { get; private set; } = start;

        public ThemePreference Load() => Value;

        public void Save(ThemePreference preference) => Value = preference;
    }

    private sealed class FakeSystem : ISystemThemeSource
    {
#pragma warning disable CS0067 // the event is part of the interface; this fake never raises it
        public event EventHandler? Changed;
#pragma warning restore CS0067

        public bool AppsUseLightTheme() => true;

        public void Dispose()
        {
        }
    }

    [Fact]
    public void Glyphs_all_parse_and_have_a_drawable_outline()
    {
        Assert.NotEmpty(Glyphs.Names);
        foreach (var name in Glyphs.Names)
        {
            var geometry = Glyphs.Get(name);
            Assert.NotNull(geometry);
            Assert.False(geometry.Bounds.IsEmpty, name);
            Assert.InRange(geometry.Bounds.Right, 1, 24.5);
            Assert.InRange(geometry.Bounds.Bottom, 1, 24.5);
        }

        Assert.Null(Glyphs.Get("no-such-icon"));
    }

    [Fact]
    public void The_windows_load_and_the_flyout_draws_every_state_in_both_themes()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Run();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    private static void Run()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var theme = new ThemeService(new MemoryStore(ThemePreference.Light), new FakeSystem(), ThemeResources.Apply);

        var brush = (SolidColorBrush)app.FindResource("Surface");
        Assert.Equal(Color.FromRgb(0xF6, 0xF7, 0xF9), brush.Color);
        foreach (var key in new[] { "ThemedWindow", "PrimaryButton", "DangerButton", "IconButton", "LinkButton", "ToggleSwitch", "StripedProgressBar", "IndeterminateProgressBar", "Card", "Pill", "NoticeBand", "InputBox" })
        {
            Assert.NotNull(app.FindResource(key));
        }

        var status = new StatusDto(
            ConnectorState.Busy, "Desk PC", "Desk PC", true, false, null,
            [new GpuStatus("GeForce RTX 3090", 24576, 10000, "581.15", "GPU-1")],
            new CurrentRunStatus("Hive", "tracking", 41), null, null, "0.4.0", "https://app.example.test");
        var states = new[]
        {
            new TrayStatusViewModel(status),
            new TrayStatusViewModel(status with { State = ConnectorState.Idle, CurrentRun = null }),
            new TrayStatusViewModel(status with { State = ConnectorState.Paused, Paused = true }),
            new TrayStatusViewModel(status with { State = ConnectorState.NotPaired, Paired = false, AccountName = null }),
            TrayStatusViewModel.ServiceNotRunning(),
        };
        var controller = new TrayController(new FakePipeClient { Status = status });
        var checks = new ChecksViewModel("Desk PC", "0.4.0", [new CheckResult("Disk space", true, null), new CheckResult("Runtime", false, "Download it.")]);

        foreach (var preference in new[] { ThemePreference.Light, ThemePreference.Dark })
        {
            theme.SetPreference(preference);
            var expected = preference == ThemePreference.Dark ? Color.FromRgb(0x14, 0x16, 0x1C) : Color.FromRgb(0xF6, 0xF7, 0xF9);
            Assert.Equal(expected, ((SolidColorBrush)app.FindResource("Surface")).Color);

            var flyout = new TrayFlyoutWindow();
            foreach (var state in states)
            {
                var view = new TrayFlyoutViewModel(state);
                flyout.Update(view);
                var flyoutContent = (UIElement)flyout.Content;
                flyoutContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(flyoutContent.DesiredSize.Width > 300);
                Assert.Equal(view.Entries.Count(e => e.Item is not null), flyout.Rows.Count);
                Assert.All(flyout.Rows, row => Assert.False(string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(row))));
            }

            Assert.Equal(3, flyout.PauseRows.Count);

            Window[] windows =
            [
                new PairingWindow(controller, theme, "https://app.example.test", () => { }),
                new ChecksWindow(theme, checks, () => Task.FromResult(checks)),
                new ConfirmWindow(theme, "Stop this job?", "It stops.", "Stop job", danger: true),
                new MainWindow(theme),
            ];
            foreach (var window in windows)
            {
                var content = (UIElement)window.Content;
                content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(content.DesiredSize.Width > 0, window.GetType().Name);
            }

            foreach (var window in windows.OfType<MainWindow>())
            {
                window.CloseForExit();
            }
        }

        var glyph = new Glyph("check", 20);
        glyph.Measure(new Size(100, 100));
        Assert.Equal(new Size(20, 20), glyph.DesiredSize);

        app.Shutdown();
    }
}
