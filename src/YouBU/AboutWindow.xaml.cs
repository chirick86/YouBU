using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace YouBU;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        Theme.Attach(this);
        VersionText.Text = Updater.CurrentText;
    }

    private void OnLink(object sender, RequestNavigateEventArgs e) =>
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
}
