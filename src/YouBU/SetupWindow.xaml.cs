using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace YouBU;

public partial class SetupWindow : Window
{
    private readonly AppStorage _storage;

    public SetupWindow(AppStorage storage)
    {
        _storage = storage;
        InitializeComponent();
        Theme.Attach(this);
        BuiltInButton.Visibility = YouTubeClient.HasBuiltInKey && File.Exists(storage.ClientSecretPath)
            ? Visibility.Visible : Visibility.Collapsed;
        if (YouTubeClient.HasBuiltInKey) return;
        Heading.Text = "API key";
        Intro.Text = "This build has no built-in key. Create one in your own free Google Cloud project.";
    }

    private void OnUseBuiltIn(object sender, RoutedEventArgs e)
    {
        File.Delete(_storage.ClientSecretPath);
        DialogResult = true;
    }

    private void OnOpen(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo((string)((Button)sender).Tag) { UseShellExecute = true });

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Google OAuth key (*.json)|*.json", Title = "Choose the downloaded key" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            YouTubeClient.ReadSecrets(dialog.FileName);
            File.Copy(dialog.FileName, _storage.ClientSecretPath, overwrite: true);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            ErrorText.Text = ex.Message;
        }
    }
}
