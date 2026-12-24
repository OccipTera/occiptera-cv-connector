using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray.Controls;
using OccipLab.Connector.Tray.Theming;
using OccipLab.Connector.Tray.Windows;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// Bug 63: the main window sat blank (a faint skeleton) until the service answered. Until the first answer it shows the OccipLab loader, named "Loading",
/// centred in the content area; the first answer, status or service-down, takes it away. The status call is held by <see cref="FakePipeClient.HoldStatus"/>.
/// </summary>
public sealed class MainWindowLoaderTests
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
    public void Window_shows_the_named_loader_and_no_cards_until_the_first_answer_then_the_cards()
    {
        WpfHost.Run(() =>
        {
            var gate = new TaskCompletionSource();
            var client = new FakePipeClient { HoldStatus = gate.Task };
            using var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
            var window = Open(theme, client);

            var loader = (Loader)window.FindName("LoadingLoader");
            var cards = (UIElement)window.FindName("CardsScroll");
            Assert.Equal(Visibility.Visible, loader.Visibility);
            Assert.True(loader.IsVisible);
            Assert.Equal("Loading", AutomationProperties.GetName(loader));
            Assert.Equal(Visibility.Collapsed, cards.Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("Hero")).Visibility);
            Assert.Null(window.View);

            gate.SetResult();
            WaitFor(() => window.View is not null);

            Assert.Equal(Visibility.Collapsed, loader.Visibility);
            Assert.Equal(Visibility.Visible, cards.Visibility);
            window.CloseForExit();
        });
    }

    [Fact]
    public void Service_down_answer_also_removes_the_loader()
    {
        WpfHost.Run(() =>
        {
            var gate = new TaskCompletionSource();
            var client = new FakePipeClient { HoldStatus = gate.Task, FailWith = new ServiceNotRunningException() };
            using var theme = new ThemeService(new MemoryStore(), new FakeSystem(), ThemeResources.Apply);
            var window = Open(theme, client);

            var loader = (Loader)window.FindName("LoadingLoader");
            Assert.Equal(Visibility.Visible, loader.Visibility);

            gate.SetResult();
            WaitFor(() => window.View is not null);

            Assert.Equal(Presentation.MainWindowMode.ServiceNotRunning, window.View!.Mode);
            Assert.Equal(Visibility.Collapsed, loader.Visibility);
            window.CloseForExit();
        });
    }

    private static MainWindow Open(ThemeService theme, FakePipeClient client)
    {
        var window = new MainWindow(theme, new MainWindowPresenter(new TrayController(client)), new MainWindowHost(() => { }, () => { }, () => { }));
        window.ShowOrActivate();
        Drain();
        return window;
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void WaitFor(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }

        Assert.True(done(), "the window did not draw the answer in time");
    }
}
