using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace YouBU;

public enum VideoVisibility { Private, Unlisted, Public, Scheduled }

public enum ItemStatus { Waiting, Uploading, AddingToPlaylist, Done, Failed }

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public sealed class PlaylistInfo : Observable
{
    private string _title = "";
    public string Id { get; set; } = "";
    public string Title { get => _title; set => Set(ref _title, value); }
}

/// <summary>One video in the queue. Everything except the live progress is saved to disk.</summary>
public sealed class UploadItem : Observable
{
    private string _title = "", _description = "", _playlistId = "", _message = "";
    private VideoVisibility _visibility;
    private DateTime? _publishAt;
    private bool _madeForKids;
    private ItemStatus _status;
    private string? _videoId;
    private double _progress;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string FilePath { get; set; } = "";
    public long SizeBytes { get; set; }

    public string Title { get => _title; set => Set(ref _title, TitleRules.Clean(value)); }
    public string Description { get => _description; set => Set(ref _description, value ?? ""); }

    // A combo box writes null while its list is being refreshed; that must not erase the choice.
    public string PlaylistId { get => _playlistId; set { if (value != null) Set(ref _playlistId, value); } }

    public VideoVisibility Visibility
    {
        get => _visibility;
        set { if (Set(ref _visibility, value)) Raise(nameof(PublishAtText)); }
    }

    /// <summary>Local time.</summary>
    public DateTime? PublishAt
    {
        get => _publishAt;
        set { if (Set(ref _publishAt, value)) Raise(nameof(PublishAtText)); }
    }

    public bool MadeForKids { get => _madeForKids; set => Set(ref _madeForKids, value); }

    public ItemStatus Status
    {
        get => _status;
        set
        {
            if (!Set(ref _status, value)) return;
            Raise(nameof(StatusText));
            Raise(nameof(CanEdit));
            Raise(nameof(CanEditPlaylist));
        }
    }

    /// <summary>Error or remark about the last attempt.</summary>
    public string Message
    {
        get => _message;
        set { if (Set(ref _message, value)) Raise(nameof(StatusText)); }
    }

    /// <summary>Set as soon as YouTube has accepted the video; it is never uploaded again after that.</summary>
    public string? VideoId
    {
        get => _videoId;
        set { if (Set(ref _videoId, value)) Raise(nameof(CanEdit)); }
    }

    /// <summary>Resumable session, valid only while <see cref="SessionKey"/> still matches.</summary>
    public string? SessionUri { get; set; }
    public string? SessionKey { get; set; }

    [JsonIgnore]
    public double Progress
    {
        get => _progress;
        set { if (Set(ref _progress, value)) Raise(nameof(StatusText)); }
    }

    [JsonIgnore] public string FileName => Path.GetFileName(FilePath);
    [JsonIgnore] public string SizeText => Format.Size(SizeBytes);
    [JsonIgnore] public bool IsBusy => Status is ItemStatus.Uploading or ItemStatus.AddingToPlaylist;
    [JsonIgnore] public bool CanEditPlaylist => !IsBusy && Status != ItemStatus.Done;
    [JsonIgnore] public bool CanEdit => CanEditPlaylist && VideoId == null;
    [JsonIgnore] public string PublishAtText =>
        Visibility != VideoVisibility.Scheduled ? "" : PublishAt?.ToString("yyyy-MM-dd HH:mm") ?? "not set";

    [JsonIgnore]
    public string StatusText => Status switch
    {
        ItemStatus.Uploading => Message.Length > 0 ? Message : $"Uploading {Progress:0}%",
        ItemStatus.AddingToPlaylist => "Adding to playlist",
        ItemStatus.Failed => "Failed: " + Message,
        _ => Message.Length > 0 ? $"{Status}: {Message}" : Status.ToString(),
    };
}

public static class TitleRules
{
    public const int MaxLength = 100;

    /// <summary>YouTube rejects angle brackets and titles longer than 100 characters.</summary>
    public static string Clean(string? title)
    {
        var text = string.Concat((title ?? "").Where(c => c is not ('<' or '>') && !char.IsControl(c))).Trim();
        if (text.Length <= MaxLength) return text;
        var cut = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return text[..cut].TrimEnd();
    }
}

public static class Format
{
    public static string Size(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1) { bytes /= 1024; i++; }
        return i < 2 ? $"{bytes:0} {units[i]}" : $"{bytes:0.0} {units[i]}";
    }
}
