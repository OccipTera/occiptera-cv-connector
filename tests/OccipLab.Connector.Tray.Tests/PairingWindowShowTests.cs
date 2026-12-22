using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Threading;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray.Flyout;
using OccipLab.Connector.Tray.Theming;
using OccipLab.Connector.Tray.Windows;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// Bug 45: Pair closed the whole tray. WPF's text engine creates <c>CultureInfo("en")</c> the first time a TextBox is laid out, which throws when the
/// process runs in invariant globalization mode, and the pairing dialog is the first window with a TextBox. The smoke test only measured the window, so
/// it never reached that path; these tests show the real window, let it lay out its text, and click Pair. WPF allows one Application per process, so
/// they run on the one application thread of <see cref="WpfHost"/>, shared with the smoke test.
/// </summary>
public sealed class PairingWindowShowTests
{
    private sealed class MemoryStore : IThemeStore
    {
        public ThemePreference Load() => ThemePreference.Light;

        public void Save(ThemePreference preference)
        {
        }
    }

    private sealed class FakeSystem : ISystemThemeSource
    {
#pragma warning disable CS0067 // part of the interface; never raised here
        public event EventHandler? Changed;
#pragma warning restore CS0067

        public bool AppsUseLightTheme() => true;

        public void Dispose()
        {
        }
    }

    [Fact]
    public void Pairing_window_shows_and_takes_a_code_without_crashing()
    {
        WpfHost.Run(() =>
        {
            var client = new FakePipeClient();
            using var shown = Show(client, out var window);

            Named<System.Windows.Controls.TextBox>(window, "CodeBox").Text = "ABCD-EFGH";
            Drain();
            Click(window);
            WaitFor(() => window.IsPaired);

            Assert.True(window.IsPaired);
            Assert.Contains(client.Calls, c => c.StartsWith("pair", StringComparison.Ordinal));
            window.Close();
        });
    }

    [Fact]
    public void Pairing_window_shows_the_problem_band_when_the_pair_call_throws_something_unexpected()
    {
        WpfHost.Run(() =>
        {
            var client = new FakePipeClient { FailWith = new TimeoutException("the pipe did not answer") };
            using var shown = Show(client, out var window);

            Named<System.Windows.Controls.TextBox>(window, "CodeBox").Text = "ABCD-EFGH";
            Drain();
            Click(window);
            WaitFor(() => Named<UIElement>(window, "ProblemBand").Visibility == Visibility.Visible);

            Assert.False(window.IsPaired);
            Assert.Equal(Visibility.Visible, Named<UIElement>(window, "ProblemBand").Visibility);
            Assert.Contains("Something went wrong", Named<System.Windows.Controls.TextBlock>(window, "ProblemText").Text, StringComparison.Ordinal);
            Assert.DoesNotContain("ABCD", Named<System.Windows.Controls.TextBlock>(window, "ProblemText").Text, StringComparison.Ordinal);
            window.Close();
        });
    }

    [Fact]
    public void Every_window_shows_lays_out_and_takes_focus_without_crashing()
    {
        // The owner's event log for bug 45 shows more than the pair dialog: a XamlParseException from XmlLanguage.GetSpecificCulture during layout (a
        // binding in a control template) and a CultureNotFoundException from InputLanguageSource when a control takes focus. Both come from invariant
        // globalization, so every window is shown, drawn and focused, not only the pair dialog.
        WpfHost.Run(() =>
        {
            var client = new FakePipeClient();
            using var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
            var controller = new TrayController(client);
            var checks = new ChecksViewModel("Desk PC", "0.4.0", [new CheckResult("Disk space", true, null), new CheckResult("Runtime", false, "Download it.")]);

            var main = new MainWindow(theme, new MainWindowPresenter(controller), new MainWindowHost(() => { }, () => { }, () => { }));
            main.ShowOrActivate();
            Drain();
            main.Focus();
            Pump(main.RefreshAsync());
            Drain();
            main.CloseForExit();

            var flyout = new TrayFlyoutWindow();
            flyout.Update(new TrayFlyoutViewModel(new TrayStatusViewModel(client.Status)));
            flyout.ShowNear(null);
            Drain();
            flyout.Focus();
            flyout.Close();

            var checksWindow = new ChecksWindow(theme, checks, () => Task.FromResult(checks));
            checksWindow.Show();
            Drain();
            checksWindow.Focus();
            checksWindow.Close();

            var confirm = new ConfirmWindow(theme, "Stop this job?", "It stops.", "Stop job", danger: true);
            confirm.Show();
            Drain();
            confirm.Focus();
            confirm.Close();

            var pairing = new PairingWindow(controller, theme, "https://app.example.test", () => { });
            pairing.Show();
            Drain();
            Assert.True(Named<System.Windows.Controls.TextBox>(pairing, "CodeBox").Focus());
            Drain();
            pairing.Close();
        });
    }

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        if (!task.IsCompleted)
        {
            Dispatcher.PushFrame(frame);
        }

        task.GetAwaiter().GetResult();
    }

    [Fact]
    public void Tray_runs_with_globalization_enabled()
    {
        // Pins the csproj setting: in invariant mode the switch is true and CultureInfo("en") throws, as it did inside WPF's text layout.
        if (AppContext.TryGetSwitch("System.Globalization.Invariant", out var invariant))
        {
            Assert.False(invariant);
        }

        Assert.Equal("en", new CultureInfo("en").Name);
    }

    private static Cleanup Show(FakePipeClient client, out PairingWindow window)
    {
        var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
        window = new PairingWindow(new TrayController(client), theme, "https://app.example.test");
        window.Show();
        Drain();
        return new Cleanup(theme);
    }

    private sealed class Cleanup(ThemeService theme) : IDisposable
    {
        public void Dispose()
        {
            theme.Dispose();
        }
    }

    private static T Named<T>(PairingWindow window, string name) => (T)window.FindName(name);

    /// <summary>Runs everything queued on the dispatcher, down to layout and render, as the message loop would.</summary>
    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Click(PairingWindow window) =>
        ((IInvokeProvider)new ButtonAutomationPeer(Named<System.Windows.Controls.Button>(window, "PrimaryButton")).GetPattern(PatternInterface.Invoke)!).Invoke();

    private static void WaitFor(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
    }
}
