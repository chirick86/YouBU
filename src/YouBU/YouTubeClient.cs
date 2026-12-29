using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Services;
using Google.Apis.Upload;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;

namespace YouBU;

public enum FailureKind
{
    /// <summary>Worth retrying in a moment.</summary>
    Transient,
    /// <summary>Every other video would fail too (limits, sign-in, API not enabled).</summary>
    StopQueue,
    /// <summary>The saved resumable session is gone; start this file again.</summary>
    SessionExpired,
    /// <summary>Only this video is affected.</summary>
    Permanent,
}

public sealed class ApiFailure(FailureKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public FailureKind Kind { get; } = kind;
}

public sealed record UploadResult(string VideoId, string? PrivacyStatus);

public interface IVideoApi
{
    string ChannelId { get; }
    Task<UploadResult> UploadAsync(UploadItem item, bool notifySubscribers, Stream content, Uri? resumeFrom,
        Action<Uri> onSession, Action<long> onProgress, CancellationToken ct);
    Task AddToPlaylistAsync(string playlistId, string videoId, CancellationToken ct);
    Task<bool> IsInPlaylistAsync(string playlistId, string videoId, CancellationToken ct);
}

public sealed class YouTubeClient : IVideoApi, IDisposable
{
    private const string UserKey = "user";
    private readonly YouTubeService _service;
    private readonly UserCredential? _credential;

    public YouTubeClient(BaseClientService.Initializer initializer, UserCredential? credential = null)
    {
        _credential = credential;
        _service = new YouTubeService(initializer);
        _service.HttpClient.Timeout = TimeSpan.FromMinutes(10); // One chunk on a slow uplink can exceed the default 100 s.
    }

    public string ChannelId { get; private set; } = "";
    public string ChannelTitle { get; private set; } = "";

    // ---- Sign-in ----

    /// <summary>Restores the saved session, or returns null when there is none.</summary>
    public static async Task<YouTubeClient?> RestoreAsync(AppStorage storage, CancellationToken ct)
    {
        if (!HasKey(storage)) return null;
        var flow = CreateFlow(storage);
        var token = await flow.LoadTokenAsync(UserKey, ct);
        return token?.RefreshToken == null ? null : await ConnectAsync(new UserCredential(flow, UserKey, token), ct);
    }

    /// <summary>Opens the default browser and waits for the user to finish there.</summary>
    public static async Task<YouTubeClient> SignInAsync(AppStorage storage, CancellationToken ct)
    {
        var flow = CreateFlow(storage);
        await flow.DeleteTokenAsync(UserKey, ct);
        var credential = await new AuthorizationCodeInstalledApp(flow, new LocalServerCodeReceiver()).AuthorizeAsync(UserKey, ct);
        return await ConnectAsync(credential, ct);
    }

    public async Task SignOutAsync(AppStorage storage)
    {
        try { if (_credential != null) await _credential.RevokeTokenAsync(CancellationToken.None); }
        catch (Exception e) when (e is TokenResponseException or HttpRequestException or TaskCanceledException) { }
        await new ProtectedTokenStore(storage.Folder).ClearAsync();
    }

    private static GoogleAuthorizationCodeFlow CreateFlow(AppStorage storage) => new(new GoogleAuthorizationCodeFlow.Initializer
    {
        ClientSecrets = File.Exists(storage.ClientSecretPath) ? ReadSecrets(storage.ClientSecretPath) : ReadBuiltInSecrets(),
        Scopes = [YouTubeService.Scope.Youtube],
        DataStore = new ProtectedTokenStore(storage.Folder),
        Prompt = "select_account consent",
    });

    private const string BuiltInKey = "client_secret.json";

    /// <summary>False only in a build made without the author's client_secret.json.</summary>
    public static bool HasBuiltInKey { get; } = typeof(YouTubeClient).Assembly.GetManifestResourceInfo(BuiltInKey) != null;

    /// <summary>The user's own key, when present, takes the place of the built-in one.</summary>
    public static bool HasKey(AppStorage storage) => HasBuiltInKey || File.Exists(storage.ClientSecretPath);

    private static ClientSecrets ReadBuiltInSecrets()
    {
        using var stream = typeof(YouTubeClient).Assembly.GetManifestResourceStream(BuiltInKey)
            ?? throw new InvalidDataException("This build has no built-in Google key.");
        return ParseSecrets(new StreamReader(stream).ReadToEnd());
    }

    public static ClientSecrets ReadSecrets(string path) => ParseSecrets(File.ReadAllText(path));

    /// <summary>Accepts only the "Desktop app" key type: a web key cannot redirect to this program.</summary>
    private static ClientSecrets ParseSecrets(string text)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(text);
            var installed = json.RootElement.GetProperty("installed");
            return new ClientSecrets
            {
                ClientId = installed.GetProperty("client_id").GetString(),
                ClientSecret = installed.GetProperty("client_secret").GetString(),
            };
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("This is not an OAuth key of the \"Desktop app\" type.", e);
        }
    }

    private static async Task<YouTubeClient> ConnectAsync(UserCredential credential, CancellationToken ct)
    {
        var client = new YouTubeClient(new() { HttpClientInitializer = credential, ApplicationName = "YouBU" }, credential);
        try
        {
            await client.LoadChannelAsync(ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task LoadChannelAsync(CancellationToken ct) => Guard(async () =>
    {
        var request = _service.Channels.List("snippet");
        request.Mine = true;
        var channel = (await request.ExecuteAsync(ct)).Items?.FirstOrDefault()
            ?? throw new ApiFailure(FailureKind.StopQueue, "This Google account has no YouTube channel.");
        ChannelId = channel.Id;
        ChannelTitle = channel.Snippet.Title;
        return true;
    }, ct);

    // ---- Playlists ----

    public Task<List<PlaylistInfo>> GetPlaylistsAsync(CancellationToken ct) => Guard(async () =>
    {
        var result = new List<PlaylistInfo>();
        string? page = null;
        do
        {
            var request = _service.Playlists.List("snippet");
            request.Mine = true;
            request.MaxResults = 50;
            request.PageToken = page;
            var response = await request.ExecuteAsync(ct);
            result.AddRange((response.Items ?? []).Select(p => new PlaylistInfo { Id = p.Id, Title = p.Snippet.Title }));
            page = response.NextPageToken;
        } while (!string.IsNullOrEmpty(page));
        return result.OrderBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }, ct);

    public Task<PlaylistInfo> CreatePlaylistAsync(string title, VideoVisibility visibility, CancellationToken ct) => Guard(async () =>
    {
        var created = await _service.Playlists.Insert(new Playlist
        {
            Snippet = new() { Title = title },
            Status = new() { PrivacyStatus = visibility.ToString().ToLowerInvariant() },
        }, "snippet,status").ExecuteAsync(ct);
        return new PlaylistInfo { Id = created.Id, Title = created.Snippet.Title };
    }, ct);

    public Task AddToPlaylistAsync(string playlistId, string videoId, CancellationToken ct) => Guard(() =>
        _service.PlaylistItems.Insert(new PlaylistItem
        {
            Snippet = new() { PlaylistId = playlistId, ResourceId = new() { Kind = "youtube#video", VideoId = videoId } },
        }, "snippet").ExecuteAsync(ct), ct);

    public Task<bool> IsInPlaylistAsync(string playlistId, string videoId, CancellationToken ct) => Guard(async () =>
    {
        var request = _service.PlaylistItems.List("id");
        request.PlaylistId = playlistId;
        request.VideoId = videoId;
        return (await request.ExecuteAsync(ct)).Items?.Count > 0;
    }, ct);

    // ---- Upload ----

    public Task<UploadResult> UploadAsync(UploadItem item, bool notifySubscribers, Stream content, Uri? resumeFrom,
        Action<Uri> onSession, Action<long> onProgress, CancellationToken ct) => Guard(async () =>
    {
        var request = _service.Videos.Insert(BuildVideo(item), "snippet,status", content, "video/*");
        request.NotifySubscribers = notifySubscribers;
        request.ChunkSize = 8 * 1024 * 1024;

        Video? video = null;
        request.ResponseReceived += v => video = v;
        request.UploadSessionData += s => onSession(s.UploadUri);
        request.ProgressChanged += p => { if (p.Status == UploadStatus.Uploading) onProgress(p.BytesSent); };

        var progress = resumeFrom == null ? await request.UploadAsync(ct) : await request.ResumeAsync(resumeFrom, ct);
        if (progress.Status != UploadStatus.Completed)
        {
            ct.ThrowIfCancellationRequested();
            if (resumeFrom != null && progress.Exception is GoogleApiException { HttpStatusCode: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone })
                throw new ApiFailure(FailureKind.SessionExpired, "The upload session has expired.", progress.Exception);
            throw progress.Exception ?? new IOException("The upload was interrupted.");
        }
        if (video?.Id == null) throw new ApiFailure(FailureKind.Permanent, "YouTube returned no video ID. Check YouTube Studio before retrying.");
        return new UploadResult(video.Id, video.Status?.PrivacyStatus);
    }, ct);

    public static Video BuildVideo(UploadItem item)
    {
        var scheduled = item.Visibility == VideoVisibility.Scheduled;
        var status = new VideoStatus
        {
            PrivacyStatus = scheduled ? "private" : item.Visibility.ToString().ToLowerInvariant(),
            SelfDeclaredMadeForKids = item.MadeForKids,
        };
        if (scheduled) status.PublishAtDateTimeOffset = new DateTimeOffset(DateTime.SpecifyKind(item.PublishAt!.Value, DateTimeKind.Local));
        return new Video { Snippet = new() { Title = item.Title, Description = item.Description, CategoryId = "22" }, Status = status };
    }

    // ---- Errors ----

    private static async Task<T> Guard<T>(Func<Task<T>> action, CancellationToken ct)
    {
        try { return await action(); }
        catch (ApiFailure) { throw; }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e) { throw Classify(e); }
    }

    public static ApiFailure Classify(Exception e)
    {
        switch (e)
        {
            case TokenResponseException:
                return new(FailureKind.StopQueue, "The Google sign-in is no longer valid. Sign in again.", e);
            case HttpRequestException or IOException or OperationCanceledException or System.Net.Sockets.SocketException:
                return new(FailureKind.Transient, "Connection problem: " + e.Message, e);
            case not GoogleApiException:
                return new(FailureKind.Permanent, e.Message, e);
        }

        var api = (GoogleApiException)e;
        var reason = api.Error?.Errors?.FirstOrDefault()?.Reason ?? "";
        var text = api.Error?.Message ?? api.Message;
        var code = (int)api.HttpStatusCode;
        switch (reason)
        {
            case "uploadLimitExceeded":
                return new(FailureKind.StopQueue, "The channel has reached its YouTube upload limit. Continue in 24 hours.", e);
            case "quotaExceeded" or "dailyLimitExceeded":
                return DailyQuota(e);
            case "accessNotConfigured":
                return new(FailureKind.StopQueue, "YouTube Data API v3 is not enabled in your Google Cloud project.", e);
            case "youtubeSignupRequired":
                return new(FailureKind.StopQueue, "This Google account has no YouTube channel.", e);
        }
        if (code == 429 || reason is "rateLimitExceeded" or "userRateLimitExceeded")
            return text.Contains("per day", StringComparison.OrdinalIgnoreCase) ? DailyQuota(e) : new(FailureKind.Transient, text, e);
        if (code == 401) return new(FailureKind.StopQueue, "The Google sign-in is no longer valid. Sign in again.", e);
        return new(code is 408 or 409 or >= 500 ? FailureKind.Transient : FailureKind.Permanent, text, e);
    }

    private static ApiFailure DailyQuota(Exception e) =>
        new(FailureKind.StopQueue, $"The daily API quota is used up. Continue after {NextQuotaReset(DateTimeOffset.UtcNow).ToLocalTime():MMM d, HH:mm}.", e);

    /// <summary>Quotas reset at midnight Pacific Time.</summary>
    public static DateTimeOffset NextQuotaReset(DateTimeOffset now)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        var midnight = TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1);
        return new DateTimeOffset(midnight, zone.GetUtcOffset(midnight));
    }

    public void Dispose() => _service.Dispose();
}
