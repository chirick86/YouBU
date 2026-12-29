using System.Windows;

namespace YouBU;

public partial class App : Application
{
    /// <summary>Given to the new version by the old one, which may still be closing.</summary>
    public const string RestartArgument = "--updated";

    private Mutex? _single;

    private static bool WaitForPrevious(Mutex single)
    {
        try { return single.WaitOne(TimeSpan.FromSeconds(20)); }
        catch (AbandonedMutexException) { return true; } // The previous version has ended; the mutex is ours.
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Theme.Start();
        // Two copies working on one queue would upload every video twice.
        _single = new Mutex(true, "YouBU.SingleInstance", out var first);
        if (!first && !(e.Args.Contains(RestartArgument) && WaitForPrevious(_single)))
        {
            MessageBox.Show("YouBU is already running.", "YouBU", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        var storage = new AppStorage();
        DispatcherUnhandledException += (_, args) =>
        {
            storage.Log("ERROR " + args.Exception);
            MessageBox.Show(args.Exception.Message, "YouBU", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        MainWindow = new MainWindow(storage);
        MainWindow.Show();
    }
}
