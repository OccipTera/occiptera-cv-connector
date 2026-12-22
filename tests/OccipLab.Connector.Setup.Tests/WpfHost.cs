using System.Windows;
using System.Windows.Threading;

namespace OccipLab.Connector.Setup.Tests;

/// <summary>
/// WPF allows one <see cref="Application"/> per process and ties it to the thread that made it, so every test that needs windows runs its body on this one
/// STA thread, which makes the application once and keeps it for the whole test run.
/// </summary>
internal static class WpfHost
{
    private static readonly Lazy<(Application App, Dispatcher Dispatcher)> Host = new(Start);

    public static Application App => Host.Value.App;

    /// <summary>Runs the body on the application's thread and rethrows what it threw.</summary>
    public static void Run(Action body)
    {
        Exception? failure = null;
        Host.Value.Dispatcher.Invoke(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static (Application, Dispatcher) Start()
    {
        using var ready = new ManualResetEventSlim();
        Application? app = null;
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return (app!, dispatcher!);
    }
}
