using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace YouBU;

public partial class MainWindow : Window
{
    private readonly AppStorage _storage;
    private readonly AppState _state;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _clock = new();
    private YouTubeClient? _client;
    private CancellationTokenSource? _signIn, _run;
    private bool _dirty, _closeAfterStop, _updateReady;
    private UpdateInfo? _update;
    private long _sessionBytes;

    public ObservableCollection<UploadItem> Items { get; } = [];
    public ObservableCollection<PlaylistInfo> Playlists { get; } = [new() { Title = "(no playlist)" }];
    public VideoVisibility[] Visibilities { get; } = Enum.GetValues<VideoVisibility>();

    public MainWindow(AppStorage storage)
    {
        _storage = storage;
        _state = storage.Load(out var damaged);
        foreach (var playlist in _state.Playlists) Playlists.Add(playlist);
        foreach (var item in _state.Items) Attach(item);

        InitializeComponent();
        Theme.Attach(this);
        ShowTheme();
        PlaylistBox.SelectedValue = _state.DefaultPlaylistId;
        VisibilityBox.SelectedItem = _state.DefaultVisibility;
        NotifyBox.IsChecked = _state.NotifySubscribers;
        DateBox.SelectedDate = DateTime.Today.AddDays(1);

        Items.CollectionChanged += (_, _) => { _dirty = true; UpdateView(); };
        _timer.Tick += (_, _) => { if (_dirty) Save(); UpdateTotals(); };
        _timer.Start();
        Loaded += async (_, _) => await Task.WhenAll(RestoreSignInAsync(), CheckForUpdateAsync());
        Closing += OnClosing;
        Closed += (_, _) => { if (_updateReady) RestartUpdated(); };
        UpdateView();
        StatusLine.Text = damaged == null ? "Ready" : "The saved queue was damaged and has been set aside: " + damaged;
    }

    // ---- Account ----

    private async Task RestoreSignInAsync()
    {
        try
        {
            if (await YouTubeClient.RestoreAsync(_storage, CancellationToken.None) is { } client) await UseClientAsync(client);
        }
        catch (Exception e) when (e is ApiFailure or InvalidDataException or IOException)
        {
            StatusLine.Text = e.Message;
        }
        UpdateView();
    }

    private async void OnSignIn(object sender, RoutedEventArgs e)
    {
        if (_signIn != null) { _signIn.Cancel(); return; }
        if (_client != null)
        {
            await _client.SignOutAsync(_storage);
            _client.Dispose();
            _client = null;
            StatusLine.Text = "Signed out";
            UpdateView();
            return;
        }
        if (!YouTubeClient.HasKey(_storage) && new SetupWindow(_storage) { Owner = this }.ShowDialog() != true) return;

        _signIn = new();
        StatusLine.Text = "Finish signing in in the browser...";
        UpdateView();
        try
        {
            await UseClientAsync(await YouTubeClient.SignInAsync(_storage, _signIn.Token));
            Activate();
        }
        catch (OperationCanceledException) { StatusLine.Text = "Sign-in cancelled"; }
        catch (Exception ex) when (ex is ApiFailure or InvalidDataException or IOException or HttpRequestException
            or Google.Apis.Auth.OAuth2.Responses.TokenResponseException)
        {
            StatusLine.Text = "Sign-in failed";
            Warn(ex.Message);
        }
        finally
        {
            _signIn.Dispose();
            _signIn = null;
            UpdateView();
        }
    }

    private async Task UseClientAsync(YouTubeClient client)
    {
        _client = client;
        _state.ChannelId = client.ChannelId;
        UpdateView();
        await LoadPlaylistsAsync();
    }

    private async void OnSetup(object sender, RoutedEventArgs e)
    {
        if (new SetupWindow(_storage) { Owner = this }.ShowDialog() != true) return;
        // A sign-in belongs to the key it was made with.
        _client?.Dispose();
        _client = null;
        await new ProtectedTokenStore(_storage.Folder).ClearAsync();
        StatusLine.Text = "The API key has been changed. Sign in again.";
        UpdateView();
    }

    // ---- Playlists ----

    private async void OnRefreshPlaylists(object sender, RoutedEventArgs e) => await LoadPlaylistsAsync();

    private async Task LoadPlaylistsAsync()
    {
        if (_client == null) return;
        try
        {
            MergePlaylists(await _client.GetPlaylistsAsync(CancellationToken.None));
            StatusLine.Text = $"Playlists loaded: {Playlists.Count - 1}";
        }
        catch (ApiFailure e) { StatusLine.Text = "Could not load playlists: " + e.Message; }
    }

    /// <summary>Updates the list in place: rebuilding it would make every combo box lose its selection.</summary>
    private void MergePlaylists(List<PlaylistInfo> fresh)
    {
        for (var i = Playlists.Count - 1; i > 0; i--)
            if (fresh.All(p => p.Id != Playlists[i].Id)) Playlists.RemoveAt(i);
        for (var i = 0; i < fresh.Count; i++)
        {
            var known = Playlists.FirstOrDefault(p => p.Id == fresh[i].Id);
            if (known == null) Playlists.Insert(Math.Min(i + 1, Playlists.Count), fresh[i]);
            else known.Title = fresh[i].Title;
        }
        if (PlaylistBox.SelectedValue == null) PlaylistBox.SelectedValue = "";
        _dirty = true;
    }

    private async void OnNewPlaylist(object sender, RoutedEventArgs e)
    {
        var dialog = new NewPlaylistWindow { Owner = this };
        if (dialog.ShowDialog() != true || _client == null) return;
        try
        {
            var created = await _client.CreatePlaylistAsync(dialog.PlaylistTitle, dialog.PlaylistVisibility, CancellationToken.None);
            Playlists.Insert(1, created);
            PlaylistBox.SelectedValue = created.Id;
            UsePlaylist.IsChecked = true;
            _dirty = true;
            StatusLine.Text = $"Playlist \"{created.Title}\" created";
        }
        catch (ApiFailure ex) { Warn("Could not create the playlist: " + ex.Message); }
    }

    // ---- Adding and arranging files ----

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await AddAsync(paths);
    }

    private async void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Add videos" };
        if (dialog.ShowDialog(this) == true) await AddAsync(dialog.FileNames);
    }

    private async void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = "Add all videos from folders" };
        if (dialog.ShowDialog(this) == true) await AddAsync(dialog.FolderNames);
    }

    private async Task AddAsync(string[] paths)
    {
        if (ReadSettings() is not { } settings) return;
        var (files, ignored) = await Task.Run(() =>
        {
            var found = VideoFiles.Collect(paths, out var skipped);
            return (found.Select(f => (Path: f, new FileInfo(f).Length)).ToList(), skipped);
        });
        var known = Items.Select(i => i.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var (path, length) in files)
        {
            if (!known.Add(path)) continue;
            var item = new UploadItem { FilePath = path, SizeBytes = length, Title = Path.GetFileNameWithoutExtension(path) };
            settings.ApplyTo(item);
            Attach(item);
            added++;
        }
        var text = $"Added: {added}";
        if (files.Count > added) text += $", already in the list: {files.Count - added}";
        if (ignored > 0) text += $", not a video: {ignored}";
        StatusLine.Text = text;
    }

    private void Attach(UploadItem item)
    {
        item.PropertyChanged += OnItemChanged;
        Items.Add(item);
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(UploadItem.Progress) or nameof(UploadItem.StatusText))) _dirty = true;
    }

    private List<UploadItem> Selected => Items.Where(Grid.SelectedItems.Contains).ToList();

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        foreach (var item in Selected.Where(i => !i.IsBusy)) Detach(item);
    }

    private void OnClearDone(object sender, RoutedEventArgs e)
    {
        foreach (var item in Items.Where(i => i.Status == ItemStatus.Done).ToList()) Detach(item);
    }

    private void Detach(UploadItem item)
    {
        item.PropertyChanged -= OnItemChanged;
        Items.Remove(item);
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void OnMoveDown(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int step)
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        var selected = Selected;
        if (step > 0) selected.Reverse();
        foreach (var item in selected)
        {
            var from = Items.IndexOf(item);
            var to = from + step;
            if (to < 0 || to >= Items.Count || selected.Contains(Items[to])) continue;
            Items.Move(from, to);
        }
        Grid.SelectedItems.Clear();
        foreach (var item in selected) Grid.SelectedItems.Add(item);
    }

    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || e.OriginalSource is TextBox) return;
        OnRemove(sender, e);
        e.Handled = true;
    }

    private void OnBeginningEdit(object? sender, DataGridBeginningEditEventArgs e) =>
        e.Cancel = e.Row.Item is not UploadItem { CanEdit: true };

    /// <summary>Scrolling the list must not change the value of the combo box used last.</summary>
    private void OnGridWheel(object sender, MouseWheelEventArgs e)
    {
        DependencyObject? node = e.OriginalSource as DependencyObject;
        while (node is Visual && node is not ComboBox && node != Grid) node = VisualTreeHelper.GetParent(node);
        if (node is not ComboBox { IsDropDownOpen: false }) return;
        e.Handled = true;
        if (FindChild<ScrollViewer>(Grid) is not { } scroll) return;
        if (e.Delta > 0) scroll.LineUp(); else scroll.LineDown();
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child as T is { } match) return match;
            if (FindChild<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateView();

    private void OnOpenVideo(object sender, RoutedEventArgs e)
    {
        if (Selected.FirstOrDefault(i => i.VideoId != null) is { } item)
            Process.Start(new ProcessStartInfo("https://youtu.be/" + item.VideoId) { UseShellExecute = true });
        else StatusLine.Text = "This video is not on YouTube yet";
    }

    private void OnShowFile(object sender, RoutedEventArgs e)
    {
        if (Selected.FirstOrDefault() is { } item) Process.Start("explorer.exe", $"/select,\"{item.FilePath}\"");
    }

    // ---- Settings panel ----

    private sealed record VideoSettings(string? PlaylistId, VideoVisibility? Visibility, DateTime? PublishAt, bool? Kids, string? Description)
    {
        public void ApplyTo(UploadItem item)
        {
            if (PlaylistId != null && item.CanEditPlaylist) item.PlaylistId = PlaylistId;
            if (!item.CanEdit) return;
            if (Visibility is { } visibility) { item.Visibility = visibility; item.PublishAt = PublishAt; }
            if (Kids is { } kids) item.MadeForKids = kids;
            if (Description != null) item.Description = Description;
        }
    }

    private VideoSettings? ReadSettings()
    {
        VideoVisibility? visibility = UseVisibility.IsChecked == true ? (VideoVisibility)VisibilityBox.SelectedItem : null;
        DateTime? publishAt = null;
        if (visibility == VideoVisibility.Scheduled)
        {
            if (DateBox.SelectedDate is not { } date || !TimeOnly.TryParse(TimeBox.Text, CultureInfo.InvariantCulture, out var time))
            {
                Warn("Enter the publish date and time (HH:mm).");
                return null;
            }
            publishAt = date.Date + time.ToTimeSpan();
        }
        return new(UsePlaylist.IsChecked == true ? PlaylistBox.SelectedValue as string ?? "" : null, visibility, publishAt,
            UseKids.IsChecked == true ? KidsBox.IsChecked == true : null,
            UseDescription.IsChecked == true ? DescriptionBox.Text.Replace("\r\n", "\n") : null);
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (ReadSettings() is not { } settings) return;
        var items = Selected;
        foreach (var item in items) settings.ApplyTo(item);
        var locked = items.Count(i => !i.CanEdit);
        StatusLine.Text = $"Settings applied to {items.Count - locked} videos" + (locked > 0 ? $", already uploaded or uploading: {locked}" : "");
    }

    private void OnVisibilityChanged(object sender, SelectionChangedEventArgs e) =>
        SchedulePanel.Visibility = VisibilityBox.SelectedItem is VideoVisibility.Scheduled
            ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    private void OnNotifyChanged(object sender, RoutedEventArgs e) => _dirty = true;

    // ---- Upload ----

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_client == null || _run != null) return;
        var queue = Items.Where(i => i.Status != ItemStatus.Done).ToList();
        if (queue.Count == 0) { StatusLine.Text = "Nothing to upload"; return; }

        var problems = queue.Select(i => (Item: i, Text: Problem(i))).Where(p => p.Text != null).ToList();
        if (problems.Count > 0)
        {
            Warn("Fix these videos first:\n\n" + string.Join("\n", problems.Take(10).Select(p => $"{p.Item.FileName}: {p.Text}"))
                + (problems.Count > 10 ? $"\n...and {problems.Count - 10} more" : ""));
            return;
        }
        var fresh = queue.Where(i => i.VideoId == null).ToList();
        var summary = $"Channel: {_client.ChannelTitle}\nVideos to upload: {fresh.Count}, {Format.Size(fresh.Sum(i => i.SizeBytes))}\n"
            + string.Concat(fresh.GroupBy(i => i.Visibility).Select(g => $"    {g.Key}: {g.Count()}\n"))
            + $"Without a playlist: {fresh.Count(i => i.PlaylistId == "")}\n\nStart?";
        if (MessageBox.Show(this, summary, "YouBU", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        _run = new();
        _sessionBytes = 0;
        _clock.Restart();
        StatusLine.Text = "Uploading...";
        SetThreadExecutionState(EsContinuous | EsSystemRequired);
        UpdateView();
        RunResult result;
        try
        {
            result = await new UploadRunner(_client, Save, _storage.Log)
            {
                NotifySubscribers = NotifyBox.IsChecked == true,
                BytesSent = bytes => _sessionBytes += bytes,
            }.RunAsync(Items, _run.Token);
        }
        finally
        {
            SetThreadExecutionState(EsContinuous);
            _run.Dispose();
            _run = null;
            UpdateView();
        }
        if (_closeAfterStop) { Close(); return; }

        var failed = Items.Count(i => i.Status == ItemStatus.Failed);
        StatusLine.Text = result.Outcome switch
        {
            RunOutcome.Cancelled => "Stopped. Press Start to continue from the same place.",
            RunOutcome.Stopped => "Paused: " + result.Message,
            _ => $"Finished. Done: {Items.Count(i => i.Status == ItemStatus.Done)}, failed: {failed}",
        };
        if (result.Outcome == RunOutcome.Stopped) Warn(result.Message + "\n\nThe rest of the queue is saved. Press Start to continue later.");
    }

    private string? Problem(UploadItem item) =>
        Playlists.All(p => p.Id != item.PlaylistId)
            ? "The chosen playlist does not exist on this channel."
            : UploadRunner.Validate(item, DateTime.Now);

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _run?.Cancel();
        StatusLine.Text = "Stopping...";
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_run != null)
        {
            e.Cancel = true;
            if (_closeAfterStop) return;
            if (MessageBox.Show(this, "An upload is running. Stop it and close? It will continue from the same place next time.",
                    "YouBU", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (_run != null)
            {
                _closeAfterStop = true;
                _run.Cancel();
                return;
            }
            e.Cancel = false; // The queue finished while the question was open.
        }
        _signIn?.Cancel();
        Save();
    }

    // ---- Update ----

    private async Task CheckForUpdateAsync()
    {
        _ = Updater.CleanUpAsync(Environment.ProcessPath!);
        try
        {
            _update = await Updater.CheckAsync();
            if (_update == null) return;
            UpdateButton.Content = "Update to " + _update.Text;
            UpdateButton.ToolTip = "Download the new version and restart YouBU";
            UpdateButton.Visibility = System.Windows.Visibility.Visible;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _storage.Log("Update check failed: " + e.Message); // Offline or GitHub is busy: the next start checks again.
        }
    }

    private async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (_update == null) return;
        if (_run != null && MessageBox.Show(this, "An upload is running. Pause it and update YouBU?\n\n"
                + "After the restart press Start: it will continue from the same place.",
                "YouBU", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        UpdateButton.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(share => UpdateButton.Content = $"Downloading {share:P0}");
            await Updater.PrepareAsync(_update, Environment.ProcessPath!, progress);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            UpdateButton.Content = "Update to " + _update.Text;
            UpdateButton.IsEnabled = true;
            Warn("Could not download the update: " + ex.Message);
            return;
        }

        _updateReady = true;
        UpdateButton.Content = "Restarting...";
        if (_run == null) { Close(); return; }
        _closeAfterStop = true; // The window closes itself once the upload has been paused.
        _run.Cancel();
    }

    /// <summary>Runs after the queue has been saved and the window closed.</summary>
    private void RestartUpdated()
    {
        var exe = Environment.ProcessPath!;
        try { Updater.Replace(exe); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _storage.Log("Update failed: " + e.Message);
            MessageBox.Show("Could not replace the program: " + e.Message, "YouBU", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Process.Start(new ProcessStartInfo(exe, App.RestartArgument) { UseShellExecute = false });
    }

    // ---- State and view ----

    private void Save()
    {
        _state.Items = [.. Items];
        _state.Playlists = [.. Playlists.Skip(1)];
        _state.DefaultPlaylistId = PlaylistBox.SelectedValue as string ?? "";
        _state.DefaultVisibility = VisibilityBox.SelectedItem as VideoVisibility? ?? VideoVisibility.Private;
        _state.NotifySubscribers = NotifyBox.IsChecked == true;
        try
        {
            _storage.Save(_state);
            _dirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _dirty = true; // Tried again on the next timer tick.
            StatusLine.Text = "Could not save the queue: " + e.Message;
        }
    }

    private void UpdateView()
    {
        var running = _run != null;
        AccountText.Text = _client == null ? "Not signed in" : _client.ChannelTitle;
        (SignInButton.Content, SignInButton.ToolTip) = _signIn != null ? (FindResource("IconCancel"), "Cancel sign-in")
            : _client != null ? (FindResource("IconSignOut"), "Sign out") : (FindResource("IconSignIn"), "Sign in with Google");
        SignInButton.IsEnabled = !running;
        KeyButton.IsEnabled = !running && _signIn == null;
        NewPlaylistButton.IsEnabled = RefreshButton.IsEnabled = _client != null;
        StartButton.IsEnabled = !running && _client != null && Items.Count > 0;
        StopButton.IsEnabled = running;
        NotifyBox.IsEnabled = !running;
        ApplyButton.Content = $"Apply to selected ({Grid.SelectedItems.Count})";
        ApplyButton.IsEnabled = Grid.SelectedItems.Count > 0;
        EmptyHint.Visibility = Items.Count == 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        UpdateTotals();
    }

    private void UpdateTotals()
    {
        double total = Items.Sum(i => (double)i.SizeBytes);
        double sent = Items.Sum(i => i.VideoId != null ? i.SizeBytes : i.SizeBytes * i.Progress / 100);
        TotalBar.Value = total > 0 ? sent / total : 0;
        if (_run is not { IsCancellationRequested: false }) return;

        var text = $"Uploaded {Items.Count(i => i.VideoId != null)} of {Items.Count}";
        var speed = _sessionBytes / Math.Max(1, _clock.Elapsed.TotalSeconds);
        if (speed > 0)
        {
            var left = TimeSpan.FromSeconds(Math.Min((total - sent) / speed, 86400 * 30));
            text += $"  |  {Format.Size(speed)}/s  |  about {(int)left.TotalHours}:{left.Minutes:00} h left";
        }
        StatusLine.Text = text;
    }

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OnTheme(object sender, RoutedEventArgs e)
    {
        _state.Theme = _state.Theme switch
        {
            AppTheme.Auto => AppTheme.Light,
            AppTheme.Light => AppTheme.Dark,
            _ => AppTheme.Auto,
        };
        _dirty = true;
        ShowTheme();
    }

    private void ShowTheme()
    {
        Theme.Apply(_state.Theme);
        (ThemeButton.Content, ThemeButton.ToolTip) = _state.Theme switch
        {
            AppTheme.Light => (FindResource("IconLight"), "Theme: light"),
            AppTheme.Dark => (FindResource("IconDark"), "Theme: dark"),
            _ => (FindResource("IconAuto"), "Theme: auto, same as Windows"),
        };
    }

    private void Warn(string text) => MessageBox.Show(this, text, "YouBU", MessageBoxButton.OK, MessageBoxImage.Warning);

    private const uint EsContinuous = 0x80000000, EsSystemRequired = 1;

    /// <summary>Keeps the PC awake while uploading.</summary>
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
