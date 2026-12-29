using System.Windows;

namespace YouBU;

public partial class App : Application
{
    private Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Theme.Start();
        // Two copies working on one queue would upload every video twice.
        _single = new Mutex(true, "YouBU.SingleInstance", out var first);
        if (!first)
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
