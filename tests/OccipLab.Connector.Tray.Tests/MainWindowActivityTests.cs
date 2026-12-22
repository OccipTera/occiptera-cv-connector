using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Presentation;
using OccipLab.Connector.Tray.Theming;
using OccipLab.Connector.Tray.Windows;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// Bug 59: pause, resume and detach took a while and the window said nothing. The window now shows the running action on the bell and on the pressed button,
/// ignores a second click, and keeps a refusal (with Dismiss and Try again) until it is dismissed. These tests run the real window with a service that answers
/// when the test says so.
/// </summary>
public sealed class MainWindowActivityTests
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

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(5);
        }

        task.GetAwaiter().GetResult();
    }

    private static void WaitFor(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }

        Assert.True(done(), "the window did not show the change in time");
    }

    private static MainWindow Open(ThemeService theme, FakePipeClient client, Func<ElevatedStart, Task<ElevatedResult>>? elevated = null)
    {
        var window = new MainWindow(theme, new MainWindowPresenter(new TrayController(client)), new MainWindowHost(() => { }, () => { }, () => { }, elevated));
        window.ShowOrActivate();
        Pump(window.RefreshAsync());
        return window;
    }

    private static void Click(System.Windows.Controls.Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void Pause_shows_its_running_label_on_the_bell_and_the_button_and_a_second_click_does_nothing()
    {
        WpfHost.Run(() =>
        {
            var gate = new TaskCompletionSource();
            var client = new FakePipeClient { HoldPause = gate.Task };
            using var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
            var window = Open(theme, client);
            Assert.Equal(BellState.Idle, window.BellDrawn);
            Assert.Equal("Pause new work", window.PauseLabelText);

            Click(window.PauseNewWorkButton);
            Drain();
            Click(window.PauseNewWorkButton);
            Drain();

            Assert.Equal(BellState.Busy, window.BellDrawn);
            Assert.Equal("Pausing...", window.PauseLabelText);
            Assert.False(window.PauseNewWorkButton.IsEnabled);
            Assert.Single(client.Calls, c => c == "pause");

            gate.SetResult();
            WaitFor(() => window.BellDrawn == BellState.Done);
            Assert.Equal("Paused new work", window.ActivityText.Title);
            Assert.Single(client.Calls, c => c == "pause");
            window.CloseForExit();
        });
    }

    [Fact]
    public void A_refused_pause_keeps_its_sentence_in_the_band_and_the_popup_and_frees_the_button()
    {
        WpfHost.Run(() =>
        {
            var client = new FakePipeClient();
            using var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
            var window = Open(theme, client);

            client.FailWith = new PipeCallFailedException("The connector service did not answer. Nothing was changed.");
            Click(window.PauseNewWorkButton);
            WaitFor(() => window.BellDrawn == BellState.Failed);

            Assert.Equal("The connector service did not answer. Nothing was changed.", window.Problem);
            var (title, detail, retry) = window.ActivityText;
            Assert.Equal("Could not pause new work", title);
            Assert.Equal(window.Problem, detail);
            Assert.True(retry);
            Assert.Equal("Pause new work", window.PauseLabelText);
            Assert.True(window.PauseNewWorkButton.IsEnabled);
            window.CloseForExit();
        });
    }

    [Fact]
    public void Detach_names_itself_in_the_bell_and_the_menu_until_the_prompt_ends_and_a_second_start_is_ignored()
    {
        WpfHost.Run(() =>
        {
            var gate = new TaskCompletionSource<ElevatedResult>();
            var starts = 0;
            using var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
            var window = Open(theme, new FakePipeClient(), _ =>
            {
                starts++;
                return gate.Task;
            });

            var first = window.RunDetachAsync();
            Drain();
            Pump(window.RunDetachAsync());

            Assert.Equal(1, starts);
            Assert.Equal(BellState.Busy, window.BellDrawn);
            Assert.Equal("Detaching this computer...", window.DetachItemText);
            Assert.False(window.DetachItemEnabled);

            gate.SetResult(new ElevatedResult(ElevatedOutcome.Done));
            Pump(first);

            Assert.Equal(BellState.Done, window.BellDrawn);
            Assert.Equal("Detached this computer", window.ActivityText.Title);
            Assert.Equal("Detach this computer...", window.DetachItemText);
            Assert.Null(window.Problem);
            window.CloseForExit();
        });
    }

    [Fact]
    public void A_cancelled_detach_is_a_failure_with_try_again_and_the_band_keeps_its_text()
    {
        WpfHost.Run(() =>
        {
            using var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
            var window = Open(theme, new FakePipeClient(), _ => Task.FromResult(new ElevatedResult(ElevatedOutcome.Cancelled)));

            Pump(window.RunDetachAsync());

            Assert.Equal(BellState.Failed, window.BellDrawn);
            Assert.Equal("Detaching was cancelled. Nothing changed.", window.Problem);
            Assert.Equal(("Could not detach this computer", "Detaching was cancelled. Nothing changed.", true), window.ActivityText);
            window.CloseForExit();
        });
    }
}
