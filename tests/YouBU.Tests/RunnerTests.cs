namespace YouBU.Tests;

public sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("youbu-test-").FullName;

    public UploadItem Video(string name, int size = 100)
    {
        var path = System.IO.Path.Combine(Path, name);
        File.WriteAllBytes(path, new byte[size]);
        return new UploadItem { FilePath = path, Title = name, SizeBytes = size, PlaylistId = "PL1", Visibility = VideoVisibility.Public };
    }

    public void Dispose() => Directory.Delete(Path, true);
}

public sealed class FakeApi : IVideoApi
{
    public string ChannelId { get; set; } = "UC1";
    public List<string> Uploaded { get; } = [];
    public List<string> InPlaylist { get; } = [];
    public List<Uri?> ResumedFrom { get; } = [];
    public Queue<Exception?> UploadErrors { get; } = new();
    public Queue<Exception?> PlaylistErrors { get; } = new();
    public Action? DuringUpload { get; set; }

    public Task<UploadResult> UploadAsync(UploadItem item, bool notify, Stream content, Uri? resumeFrom,
        Action<Uri> onSession, Action<long> onProgress, CancellationToken ct)
    {
        ResumedFrom.Add(resumeFrom);
        if (resumeFrom == null) onSession(new Uri("https://upload.test/" + item.Title));
        DuringUpload?.Invoke();
        ct.ThrowIfCancellationRequested();
        if (UploadErrors.TryDequeue(out var error) && error != null) throw error;
        Uploaded.Add(item.Title);
        return Task.FromResult(new UploadResult("id-" + item.Title, "public"));
    }

    public Task AddToPlaylistAsync(string playlistId, string videoId, CancellationToken ct)
    {
        if (PlaylistErrors.TryDequeue(out var error) && error != null)
        {
            if (error.Message == "lost response") InPlaylist.Add(videoId);
            throw error;
        }
        InPlaylist.Add(videoId);
        return Task.CompletedTask;
    }

    public Task<bool> IsInPlaylistAsync(string playlistId, string videoId, CancellationToken ct) =>
        Task.FromResult(InPlaylist.Contains(videoId));
}

public sealed class RunnerTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeApi _api = new();
    public void Dispose() => _temp.Dispose();

    private Task<RunResult> Run(IList<UploadItem> items, CancellationToken ct = default) =>
        new UploadRunner(_api, () => { }, delay: (_, _) => Task.CompletedTask).RunAsync(items, ct);

    private static ApiFailure Failure(FailureKind kind, string text = "x") => new(kind, text);

    [Fact]
    public async Task Uploads_in_order_and_fills_the_playlist()
    {
        var items = new List<UploadItem> { _temp.Video("b"), _temp.Video("a"), _temp.Video("c") };
        items[2].PlaylistId = "";
        Assert.Equal(RunOutcome.Finished, (await Run(items)).Outcome);
        Assert.Equal(["b", "a", "c"], _api.Uploaded);
        Assert.Equal(["id-b", "id-a"], _api.InPlaylist);
        Assert.All(items, i => Assert.Equal(ItemStatus.Done, i.Status));
    }

    [Fact]
    public async Task Limit_stops_the_queue_and_the_next_run_continues()
    {
        var items = new List<UploadItem> { _temp.Video("a"), _temp.Video("b"), _temp.Video("c") };
        _api.UploadErrors.Enqueue(null);
        _api.UploadErrors.Enqueue(Failure(FailureKind.StopQueue, "limit"));
        var result = await Run(items);
        Assert.Equal((RunOutcome.Stopped, "limit"), (result.Outcome, result.Message));
        Assert.Equal([ItemStatus.Done, ItemStatus.Waiting, ItemStatus.Waiting], items.Select(i => i.Status));
        await Run(items);
        Assert.Equal(["a", "b", "c"], _api.Uploaded);
    }

    [Fact]
    public async Task One_bad_video_does_not_stop_the_others()
    {
        var items = new List<UploadItem> { _temp.Video("a"), _temp.Video("b"), _temp.Video("c") };
        File.Delete(items[1].FilePath);
        _api.UploadErrors.Enqueue(Failure(FailureKind.Permanent));
        Assert.Equal(RunOutcome.Finished, (await Run(items)).Outcome);
        Assert.Equal([ItemStatus.Failed, ItemStatus.Failed, ItemStatus.Done], items.Select(i => i.Status));
    }

    [Fact]
    public async Task Playlist_failure_never_uploads_the_video_again()
    {
        var items = new List<UploadItem> { _temp.Video("a") };
        _api.PlaylistErrors.Enqueue(Failure(FailureKind.Permanent));
        await Run(items);
        Assert.Equal(ItemStatus.Failed, items[0].Status);
        await Run(items);
        Assert.Equal(ItemStatus.Done, items[0].Status);
        Assert.Single(_api.Uploaded);
        Assert.Single(_api.InPlaylist);
    }

    [Fact]
    public async Task Lost_playlist_response_makes_no_duplicate_entry()
    {
        _api.PlaylistErrors.Enqueue(Failure(FailureKind.Transient, "lost response"));
        await Run([_temp.Video("a")]);
        Assert.Single(_api.InPlaylist);
    }

    [Fact]
    public async Task Cancelled_upload_resumes_the_same_session()
    {
        var item = _temp.Video("a");
        using var cts = new CancellationTokenSource();
        _api.DuringUpload = cts.Cancel;
        Assert.Equal(RunOutcome.Cancelled, (await Run([item], cts.Token)).Outcome);
        Assert.Equal(ItemStatus.Waiting, item.Status);
        _api.DuringUpload = null;
        await Run([item]);
        Assert.Equal([null, new Uri("https://upload.test/a")], _api.ResumedFrom);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("file")]
    [InlineData("channel")]
    public async Task Changed_video_starts_a_new_session(string change)
    {
        var item = _temp.Video("a");
        _api.UploadErrors.Enqueue(Failure(FailureKind.StopQueue));
        await Run([item]);
        if (change == "title") item.Title = "new";
        if (change == "file") File.WriteAllBytes(item.FilePath, new byte[200]);
        if (change == "channel") _api.ChannelId = "UC2";
        await Run([item]);
        Assert.Equal([null, null], _api.ResumedFrom);
    }

    [Fact]
    public async Task Expired_session_starts_over()
    {
        var item = _temp.Video("a");
        _api.UploadErrors.Enqueue(Failure(FailureKind.Transient));
        _api.UploadErrors.Enqueue(Failure(FailureKind.SessionExpired));
        await Run([item]);
        Assert.Equal([null, new Uri("https://upload.test/a"), null], _api.ResumedFrom);
        Assert.Equal(ItemStatus.Done, item.Status);
    }

    [Fact]
    public async Task Endless_connection_problem_pauses_the_queue()
    {
        for (var i = 0; i < 50; i++) _api.UploadErrors.Enqueue(Failure(FailureKind.Transient, "offline"));
        var items = new List<UploadItem> { _temp.Video("a"), _temp.Video("b") };
        Assert.Equal(RunOutcome.Stopped, (await Run(items)).Outcome);
        Assert.All(items, i => Assert.Equal(ItemStatus.Waiting, i.Status));
    }

    [Fact]
    public void Validation_checks_the_schedule()
    {
        var item = _temp.Video("a");
        var now = new DateTime(2027, 1, 1, 12, 0, 0);
        Assert.Null(UploadRunner.Validate(item, now));
        item.Visibility = VideoVisibility.Scheduled;
        Assert.NotNull(UploadRunner.Validate(item, now));
        item.PublishAt = now.AddHours(-1);
        Assert.NotNull(UploadRunner.Validate(item, now));
        item.PublishAt = now.AddHours(1);
        Assert.Null(UploadRunner.Validate(item, now));
    }
}
