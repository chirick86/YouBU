using System.Windows;

namespace YouBU;

public partial class NewPlaylistWindow : Window
{
    public NewPlaylistWindow()
    {
        InitializeComponent();
        Theme.Attach(this);
        VisibilityBox.ItemsSource = new[] { VideoVisibility.Public, VideoVisibility.Unlisted, VideoVisibility.Private };
        VisibilityBox.SelectedIndex = 0;
    }

    public string PlaylistTitle => TitleBox.Text.Trim();
    public VideoVisibility PlaylistVisibility => (VideoVisibility)VisibilityBox.SelectedItem;

    private void OnCreate(object sender, RoutedEventArgs e)
    {
        if (PlaylistTitle.Length > 0) DialogResult = true;
    }
}
