using System.Net;
using System.Text;
using Google.Apis.Http;

namespace YouBU.Tests;

/// <summary>Speaks YouTube's resumable upload protocol, so the real Google library is exercised offline.</summary>
public sealed class FakeYouTube : HttpMessageHandler
{
    public MemoryStream Received { get; } = new();
    public string Metadata { get; private set; } = "";
    public string Query { get; private set; } = "";
    public int Sessions { get; private set; }
    public int DataRequests { get; private set; }
    public long? BreakAfterBytes { get; set; }
    private bool _offline;
    public void Reconnect() => (_offline, BreakAfterBytes) = (false, null);
    public bool SessionGone { get; set; }
    public (HttpStatusCode Code, string Reason, string Message)? InitError { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method == HttpMethod.Post)
        {
            if (InitError is { } e)
                return Json(e.Code, $$$"""{"error":{"code":{{{(int)e.Code}}},"message":"{{{e.Message}}}","errors":[{"reason":"{{{e.Reason}}}","message":"{{{e.Message}}}"}]}}""");
            Sessions++;
            Query = request.RequestUri!.Query;
            Metadata = await ReadText(request.Content!, ct);
            var started = Json(HttpStatusCode.OK, "");
            started.Headers.Location = new Uri("https://upload.test/session");
            return started;
        }
        // A real outage breaks the status queries too, not only the data.
        if (_offline) throw new HttpRequestException("connection lost");
        if (SessionGone) return Json(HttpStatusCode.NotFound, "");
        var range = request.Content!.Headers.ContentRange!;
        if (range.HasRange)
        {
            DataRequests++;
            Assert.Equal(Received.Length, range.From);
            if (BreakAfterBytes is { } limit)
            {
                var part = new byte[limit];
                await (await request.Content.ReadAsStreamAsync(ct)).ReadExactlyAsync(part, ct);
                Received.Write(part);
                _offline = true;
                throw new HttpRequestException("connection lost");
            }
            await request.Content.CopyToAsync(Received, ct);
        }
        if (Received.Length == range.Length)
            return Json(HttpStatusCode.OK, """{"id":"VID","status":{"privacyStatus":"public"}}""");
        var partial = Json(HttpStatusCode.PermanentRedirect, "");
        if (Received.Length > 0) partial.Headers.TryAddWithoutValidation("Range", $"bytes=0-{Received.Length - 1}");
        return partial;
    }

    private static async Task<string> ReadText(HttpContent content, CancellationToken ct)
    {
        var bytes = await content.ReadAsByteArrayAsync(ct);
        if (!content.Headers.ContentEncoding.Contains("gzip")) return Encoding.UTF8.GetString(bytes);
        using var zip = new System.IO.Compression.GZipStream(new MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress);
        return await new StreamReader(zip).ReadToEndAsync(ct);
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public YouTubeClient Client() => new(new() { ApplicationName = "test", HttpClientFactory = new Factory(this) }, uploadHandler: this);

    private sealed class Factory(HttpMessageHandler handler) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }
}

public sealed class ClientTests
{
    private static readonly byte[] Data = Enumerable.Range(0, 20 * 1024 * 1024).Select(i => (byte)(i * 31 >> 3)).ToArray();
    private static UploadItem Item() => new() { Title = "Привет", Visibility = VideoVisibility.Public };

    [Fact]
    public async Task Sends_the_file_and_its_settings()
    {
        var server = new FakeYouTube();
        var sent = new List<long>();
        var result = await server.Client().UploadAsync(Item(), false, new MemoryStream(Data), null, _ => { }, sent.Add, default);
        Assert.Equal("VID", result.VideoId);
        Assert.Equal(Data, server.Received.ToArray());
        Assert.Contains("\"privacyStatus\":\"public\"", server.Metadata);
        Assert.Contains("Привет", server.Metadata);
        Assert.Contains("notifySubscribers=false", server.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Data.Length, sent[^1]);
        Assert.Equal(1, server.DataRequests); // One continuous request: pauses between chunks made uploads slow.
    }

    [Fact]
    public async Task Resumes_after_a_break_without_resending()
    {
        var server = new FakeYouTube { BreakAfterBytes = 8 * 1024 * 1024 };
        Uri? session = null;
        var failure = await Assert.ThrowsAsync<ApiFailure>(() =>
            server.Client().UploadAsync(Item(), false, new MemoryStream(Data), null, u => session = u, _ => { }, default));
        Assert.Equal(FailureKind.Transient, failure.Kind);
        Assert.Equal(8 * 1024 * 1024, server.Received.Length);

        server.Reconnect();
        // A new client stands for a restarted application.
        await server.Client().UploadAsync(Item(), false, new MemoryStream(Data), session, _ => { }, _ => { }, default);
        Assert.Equal(Data, server.Received.ToArray());
        Assert.Equal(1, server.Sessions);

        // Even a session that had already finished returns the same video instead of a second copy.
        var again = await server.Client().UploadAsync(Item(), false, new MemoryStream(Data), session, _ => { }, _ => { }, default);
        Assert.Equal("VID", again.VideoId);
        Assert.Equal(1, server.Sessions);
    }

    private sealed class NoQuic : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpVersion.Version30, request.Version);
            Calls++;
            throw new HttpRequestException("UDP is blocked");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Falls_back_to_TCP_when_HTTP3_is_blocked(bool ask)
    {
        var (server, quic) = (new FakeYouTube(), new NoQuic());
        using var sender = new ResumableSender(server, quic);
        var video = await sender.SendAsync(new Uri("https://upload.test/session"), new MemoryStream(Data), ask, _ => { }, default);
        Assert.Equal("VID", video.Id);
        Assert.Equal(Data, server.Received.ToArray());
        Assert.Equal(1, quic.Calls);
    }

    [Fact]
    public async Task Reports_an_expired_session()
    {
        var server = new FakeYouTube { SessionGone = true };
        var failure = await Assert.ThrowsAsync<ApiFailure>(() => server.Client().UploadAsync(Item(), false,
            new MemoryStream(Data), new Uri("https://upload.test/session"), _ => { }, _ => { }, default));
        Assert.Equal(FailureKind.SessionExpired, failure.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "uploadLimitExceeded", "too many", FailureKind.StopQueue)]
    [InlineData(HttpStatusCode.Forbidden, "quotaExceeded", "quota", FailureKind.StopQueue)]
    [InlineData(HttpStatusCode.TooManyRequests, "rateLimitExceeded", "Quota exceeded: Video Uploads per day", FailureKind.StopQueue)]
    [InlineData(HttpStatusCode.Forbidden, "accessNotConfigured", "disabled", FailureKind.StopQueue)]
    [InlineData(HttpStatusCode.Unauthorized, "authError", "bad token", FailureKind.StopQueue)]
    [InlineData(HttpStatusCode.BadRequest, "invalidTitle", "bad title", FailureKind.Permanent)]
    public async Task Classifies_server_errors(HttpStatusCode code, string reason, string message, FailureKind expected)
    {
        var server = new FakeYouTube { InitError = (code, reason, message) };
        var failure = await Assert.ThrowsAsync<ApiFailure>(() =>
            server.Client().UploadAsync(Item(), false, new MemoryStream(Data), null, _ => { }, _ => { }, default));
        Assert.Equal(expected, failure.Kind);
    }

    [Fact]
    public void Scheduled_video_is_private_until_its_time()
    {
        var item = Item();
        item.Visibility = VideoVisibility.Scheduled;
        item.PublishAt = new DateTime(2027, 5, 1, 18, 30, 0);
        var status = YouTubeClient.BuildVideo(item).Status;
        Assert.Equal("private", status.PrivacyStatus);
        Assert.Equal(item.PublishAt, status.PublishAtDateTimeOffset!.Value.LocalDateTime);
    }

    [Fact]
    public void Quota_resets_at_Pacific_midnight() =>
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 8, 0, 0, TimeSpan.Zero),
            YouTubeClient.NextQuotaReset(new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero)).ToUniversalTime());
}

public sealed class StorageTests : IDisposable
{
    private readonly TempFolder _temp = new();
    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Queue_survives_a_restart()
    {
        var item = _temp.Video("a.mp4");
        item.Status = ItemStatus.Uploading;
        item.SessionUri = "https://upload.test/1";
        new AppStorage(_temp.Path).Save(new AppState { Items = [item] });
        var loaded = Assert.Single(new AppStorage(_temp.Path).Load(out _).Items);
        Assert.Equal((item.Id, item.SessionUri, "PL1", VideoVisibility.Public, ItemStatus.Waiting),
            (loaded.Id, loaded.SessionUri, loaded.PlaylistId, loaded.Visibility, loaded.Status));
    }

    [Fact]
    public void Damaged_queue_is_kept_aside()
    {
        File.WriteAllText(Path.Combine(_temp.Path, "state.json"), "{ broken");
        Assert.Empty(new AppStorage(_temp.Path).Load(out var damaged).Items);
        Assert.Equal("{ broken", File.ReadAllText(damaged!));
    }

    [Fact]
    public async Task Token_is_encrypted_and_readable()
    {
        var store = new ProtectedTokenStore(_temp.Path);
        await store.StoreAsync("user", new Google.Apis.Auth.OAuth2.Responses.TokenResponse { RefreshToken = "secret-token" });
        Assert.DoesNotContain("secret-token", File.ReadAllText(Directory.GetFiles(_temp.Path, "token-*.bin").Single()));
        Assert.Equal("secret-token", (await store.GetAsync<Google.Apis.Auth.OAuth2.Responses.TokenResponse>("user")).RefreshToken);
        await store.ClearAsync();
        Assert.Null(await store.GetAsync<Google.Apis.Auth.OAuth2.Responses.TokenResponse>("user"));
    }

    [Fact]
    public void Only_a_desktop_key_is_accepted()
    {
        var path = Path.Combine(_temp.Path, "key.json");
        File.WriteAllText(path, """{"web":{"client_id":"a","client_secret":"b"}}""");
        Assert.Throws<InvalidDataException>(() => YouTubeClient.ReadSecrets(path));
        File.WriteAllText(path, """{"installed":{"client_id":"a","client_secret":"b"}}""");
        Assert.Equal("a", YouTubeClient.ReadSecrets(path).ClientId);
    }

    [Fact]
    public void Folders_are_expanded_and_sorted_naturally()
    {
        _temp.Video("10.mp4"); _temp.Video("2.MKV"); _temp.Video("notes.txt");
        Assert.Equal(["2.MKV", "10.mp4"], VideoFiles.Collect([_temp.Path], out _).Select(Path.GetFileName));
    }

    [Fact]
    public void Titles_fit_the_YouTube_rules()
    {
        Assert.Equal("a b", TitleRules.Clean(" a< b> "));
        Assert.Equal(100, TitleRules.Clean(new string('x', 150)).Length);
    }
}
