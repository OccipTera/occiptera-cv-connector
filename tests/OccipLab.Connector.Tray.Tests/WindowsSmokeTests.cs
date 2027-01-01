using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray.Controls;
using OccipLab.Connector.Tray.Flyout;
using OccipLab.Connector.Tray.Theming;
using OccipLab.Connector.Tray.Windows;

namespace OccipLab.Connector.Tray.Tests;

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
        WpfHost.Run(Run);
    }

    private static void Pump(Task task)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        if (!task.IsCompleted)
        {
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        task.GetAwaiter().GetResult();
    }

    /// <summary>The main window draws what the service says: the rows are made per GPU, job and runtime, the hero and the service-down view replace the cards.</summary>
    private static void DrawEveryState(ThemeService theme, ThemePreference preference)
    {
        var client = new FakePipeClient();
        var presenter = new MainWindowPresenter(new TrayController(client));
        var host = new MainWindowHost(() => { }, () => { }, () => { });
        var shown = new MainWindow(theme, presenter, host);
        var run = new RunStatus("01JA", "tracking", "Hive entrance", 41, "tracking", 412, 1000, RunPhase.Running, DateTimeOffset.UtcNow);
        var missing = new RuntimeStatus("training", "1.2.0", RuntimePhase.Missing, 0, 0, 500_000_000, 0, null, null);
        var downloading = new RuntimeStatus("tracking", "1.4.0", RuntimePhase.Downloading, 1_000_000_000, 3_000_000_000, 2_000_000_000, 1_000_000, null, null);
        var busy = client.Status with
        {
            State = ConnectorState.Busy,
            Gpus =
            [
                new GpuStatus("GeForce RTX 3090", 24576, 10000, "581.15", "GPU-11111111-2222-3333-4444-555555555555", true, "tracking"),
                new GpuStatus("GeForce RTX 3060", 12288, 11000, "581.15", "GPU-66666666-7777-8888-9999-000000000000", false),
            ],
            Runs = [run],
            Runtimes = [downloading, missing],
        };

        client.Status = busy;
        Pump(shown.RefreshAsync());
        Assert.Equal(MainWindowMode.Cards, shown.View!.Mode);
        Assert.Equal(2, ((System.Windows.Controls.Panel)shown.FindName("GpuRows")).Children.Count);
        Assert.Single(((System.Windows.Controls.Panel)shown.FindName("JobRows")).Children);
        Assert.Equal(2, ((System.Windows.Controls.Panel)shown.FindName("RuntimeRows")).Children.Count);
        Assert.Equal(Visibility.Visible, ((UIElement)shown.FindName("CardsScroll")).Visibility);
        WriteShotIfAsked((UIElement)shown.Content, "MainWindowBusy", preference);

        // A second answer updates the rows in place: the same row objects, a job that ended gone.
        var firstGpuRow = ((System.Windows.Controls.Panel)shown.FindName("GpuRows")).Children[0];
        client.Status = busy with { Runs = [] };
        Pump(shown.RefreshAsync());
        Assert.Same(firstGpuRow, ((System.Windows.Controls.Panel)shown.FindName("GpuRows")).Children[0]);
        Assert.Empty(((System.Windows.Controls.Panel)shown.FindName("JobRows")).Children);

        client.Status = client.Status with { State = ConnectorState.NotPaired, Paired = false };
        Pump(shown.RefreshAsync());
        Assert.Equal(MainWindowMode.NotPaired, shown.View!.Mode);
        Assert.Equal(Visibility.Visible, ((UIElement)shown.FindName("Hero")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((UIElement)shown.FindName("CardsScroll")).Visibility);

        client.FailWith = new ServiceNotRunningException();
        Pump(shown.RefreshAsync());
        Assert.Equal(MainWindowMode.ServiceNotRunning, shown.View!.Mode);
        Assert.False(((UIElement)shown.FindName("DownloadsButton")).IsEnabled, preference.ToString());
        shown.CloseForExit();
    }

    /// <summary>The notice band keeps its buttons across refreshes, and Start it and Detach report a cancelled or failed prompt in words.</summary>
    private static void NoticeAndElevatedFlows(ThemeService theme)
    {
        var client = new FakePipeClient();
        client.Status = client.Status with { Runtimes = [new RuntimeStatus("training", "1.2.0", RuntimePhase.Missing, 0, 0, 500_000_000, 0, null, null)] };
        var next = new ElevatedResult(ElevatedOutcome.Cancelled);
        Exception? throwing = null;
        var starts = new List<ElevatedStart>();
        var host = new MainWindowHost(() => { }, () => { }, () => { }, start =>
        {
            starts.Add(start);
            return throwing is null ? Task.FromResult(next) : Task.FromException<ElevatedResult>(throwing);
        });
        var window = new MainWindow(theme, new MainWindowPresenter(new TrayController(client)), host);

        Pump(window.RefreshAsync());
        var buttons = window.BandButtons.ToList();
        Assert.Equal(["Download now", "Later"], buttons.Select(b => System.Windows.Automation.AutomationProperties.GetName(b)).ToArray());
        Pump(window.RefreshAsync());
        Pump(window.RefreshAsync());
        Assert.True(buttons.SequenceEqual(window.BandButtons), "the notice buttons must survive a refresh");

        Pump(window.RunDetachAsync());
        Assert.Equal("Detaching was cancelled. Nothing changed.", window.Problem);
        Assert.Equal("unpair", starts[^1].Arguments);
        Assert.EndsWith("occiplab-connector.exe", starts[^1].FileName, StringComparison.Ordinal);

        next = new ElevatedResult(ElevatedOutcome.Failed, 5);
        Pump(window.RunDetachAsync());
        Assert.Contains("did not finish (code 5)", window.Problem, StringComparison.Ordinal);

        throwing = new InvalidOperationException("boom");
        Pump(window.RunDetachAsync());
        Assert.Contains("did not finish", window.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", window.Problem, StringComparison.Ordinal);

        throwing = null;
        next = new ElevatedResult(ElevatedOutcome.Done);
        Pump(window.RunDetachAsync());
        Assert.Null(window.Problem);

        client.FailWith = new ServiceNotRunningException();
        Pump(window.RefreshAsync());
        next = new ElevatedResult(ElevatedOutcome.Cancelled);
        Pump(window.StartServiceAsync());
        Assert.Equal("Starting the service was cancelled. Nothing changed.", window.Problem);
        Assert.Equal("start OccipLabConnector", starts[^1].Arguments);
        next = new ElevatedResult(ElevatedOutcome.Failed, 5);
        Pump(window.StartServiceAsync());
        Assert.Contains("Starting the service did not finish (code 5)", window.Problem, StringComparison.Ordinal);
        window.CloseForExit();
    }

    private static void Run()
    {
        var app = WpfHost.App;
        using var theme = new ThemeService(new MemoryStore(ThemePreference.Light), new FakeSystem(), ThemeResources.Apply);

        var brush = (SolidColorBrush)app.FindResource("Surface");
        Assert.Equal(Color.FromRgb(0xFA, 0xFA, 0xFB), brush.Color);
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
            var expected = preference == ThemePreference.Dark ? Color.FromRgb(0x17, 0x18, 0x1C) : Color.FromRgb(0xFA, 0xFA, 0xFB);
            Assert.Equal(expected, ((SolidColorBrush)app.FindResource("Surface")).Color);

            var flyout = new TrayFlyoutWindow();
            foreach (var state in states)
            {
                var view = new TrayFlyoutViewModel(state);
                flyout.Update(view);
                var flyoutContent = (UIElement)flyout.Content;
                flyoutContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(flyoutContent.DesiredSize.Width > 300);
                if (state == states[0])
                {
                    WriteShotIfAsked(flyoutContent, "TrayFlyout", preference);
                }

                Assert.Equal(view.Entries.Count(e => e.Item is not null), flyout.Rows.Count);
                Assert.All(flyout.Rows, row => Assert.False(string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(row))));
            }

            Assert.Equal(3, flyout.PauseRows.Count);

            Window[] windows =
            [
                new PairingWindow(controller, theme, "https://app.example.test", () => { }),
                new ChecksWindow(theme, checks, () => Task.FromResult(checks)),
                new ConfirmWindow(theme, "Stop this job?", "It stops.", "Stop job", danger: true),
                new MainWindow(theme, new MainWindowPresenter(controller), new MainWindowHost(() => { }, () => { }, () => { })),
            ];
            foreach (var window in windows)
            {
                var content = (UIElement)window.Content;
                content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(content.DesiredSize.Width > 0, window.GetType().Name);
                WriteShotIfAsked(content, window.GetType().Name, preference);
            }

            DrawEveryState(theme, preference);
            NoticeAndElevatedFlows(theme);
            foreach (var window in windows.OfType<MainWindow>())
            {
                window.CloseForExit();
            }
        }

        var glyph = new Glyph("check", 20);
        glyph.Measure(new Size(100, 100));
        Assert.Equal(new Size(20, 20), glyph.DesiredSize);
    }

    /// <summary>With <c>TRAY_SHOTS_DIR</c> set, the picture of a window's content is written there (<c>MainWindow-dark.png</c>, ...) to compare with the mocks.</summary>
    private static void WriteShotIfAsked(UIElement content, string name, ThemePreference preference)
    {
        var folder = Environment.GetEnvironmentVariable("TRAY_SHOTS_DIR");
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = content.DesiredSize;
        content.Arrange(new Rect(size));
        content.UpdateLayout();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(folder);
        using var stream = File.Create(Path.Combine(folder, $"{name}-{preference.ToString().ToLowerInvariant()}.png"));
        encoder.Save(stream);
    }
}
