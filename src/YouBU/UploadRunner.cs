using System.Security.Cryptography;
using System.Text;

namespace YouBU;

public enum RunOutcome { Finished, Cancelled, Stopped }

public sealed record RunResult(RunOutcome Outcome, string Message = "");

/// <summary>
/// Uploads the queue one video at a time. Must be started on the thread that owns the items;
/// all item changes happen on that thread.
/// </summary>
public sealed class UploadRunner(
    IVideoApi api,
    Action save,
    Action<string>? log = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private static readonly int[] RetrySeconds = [5, 15, 30, 60, 120, 300];
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;

    public bool NotifySubscribers { get; init; }

    /// <summary>Reports newly sent bytes, for the speed display.</summary>
    public Action<long>? BytesSent { get; init; }

    public async Task<RunResult> RunAsync(IList<UploadItem> items, CancellationToken ct)
    {
        var attempted = new HashSet<Guid>();
        // Looked up every time, so files added or removed during the run are respected.
        while (items.FirstOrDefault(i => i.Status != ItemStatus.Done && !attempted.Contains(i.Id)) is { } item)
        {
            if (ct.IsCancellationRequested) return new(RunOutcome.Cancelled);
            attempted.Add(item.Id);
            try
            {
                await ProcessAsync(item, ct);
                log?.Invoke($"DONE {item.VideoId} \"{item.Title}\" {item.FilePath}");
            }
            catch (OperationCanceledException)
            {
                item.Message = "";
                item.Status = ItemStatus.Waiting;
                return new(RunOutcome.Cancelled);
            }
            catch (ApiFailure e) when (e.Kind is FailureKind.StopQueue or FailureKind.Transient)
            {
                item.Message = "";
                item.Status = ItemStatus.Waiting;
                log?.Invoke($"STOPPED {item.FilePath}: {e.Message}");
                return new(RunOutcome.Stopped, e.Message);
            }
            catch (Exception e) when (e is ApiFailure or IOException or UnauthorizedAccessException)
            {
                item.Message = item.VideoId == null ? e.Message : "uploaded, but not added to the playlist: " + e.Message;
                item.Status = ItemStatus.Failed;
                log?.Invoke($"FAILED {item.FilePath}: {e.Message}");
            }
            finally
            {
                save();
            }
        }
        return new(RunOutcome.Finished);
    }

    /// <summary>Returns why the item cannot be uploaded, or null when it is fine.</summary>
    public static string? Validate(UploadItem item, DateTime now)
    {
        if (item.VideoId != null) return null;
        if (!File.Exists(item.FilePath)) return "File not found.";
        if (new FileInfo(item.FilePath).Length == 0) return "The file is empty.";
        if (item.Title.Length == 0) return "The title is empty.";
        if (Encoding.UTF8.GetByteCount(item.Description) > 5000) return "The description is longer than 5000 bytes.";
        if (item.Description.Contains('<') || item.Description.Contains('>')) return "The description must not contain < or >.";
        if (item.Visibility == VideoVisibility.Scheduled)
        {
            if (item.PublishAt == null) return "The publish time is not set.";
            if (item.PublishAt <= now) return "The publish time is in the past.";
        }
        return null;
    }

    private async Task ProcessAsync(UploadItem item, CancellationToken ct)
    {
        if (Validate(item, DateTime.Now) is { } problem) throw new ApiFailure(FailureKind.Permanent, problem);

        var uploadedEarlier = item.VideoId != null;
        var remark = "";
        item.Message = "";
        if (!uploadedEarlier) remark = await UploadAsync(item, ct);

        if (item.PlaylistId.Length > 0)
        {
            item.Status = ItemStatus.AddingToPlaylist;
            // After an interrupted attempt the video may already be there; adding it twice makes a duplicate entry.
            var check = uploadedEarlier;
            await RetryAsync(item, async () =>
            {
                if (check && await api.IsInPlaylistAsync(item.PlaylistId, item.VideoId!, ct)) return;
                check = true;
                await api.AddToPlaylistAsync(item.PlaylistId, item.VideoId!, ct);
            }, () => false, ct);
        }
        item.Progress = 100;
        item.Message = remark;
        item.Status = ItemStatus.Done;
    }

    private async Task<string> UploadAsync(UploadItem item, CancellationToken ct)
    {
        await using var file = new FileStream(item.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var key = SessionKeyOf(item, file.Length);
        if (item.SessionKey != key) item.SessionUri = null;
        item.SizeBytes = file.Length;
        item.Status = ItemStatus.Uploading;

        UploadResult? result = null;
        long sent = item.SessionUri == null ? 0 : -1, sentAtLastFailure = 0;
        await RetryAsync(item, async () =>
        {
            try
            {
                file.Position = 0;
                result = await api.UploadAsync(item, NotifySubscribers, file,
                    item.SessionUri == null ? null : new Uri(item.SessionUri),
                    uri => OnOwnerThread(() =>
                    {
                        item.SessionUri = uri.ToString();
                        item.SessionKey = key;
                        save();
                    }),
                    bytes => OnOwnerThread(() =>
                    {
                        // The first report of a resumed upload includes bytes sent earlier.
                        if (sent >= 0 && bytes > sent) BytesSent?.Invoke(bytes - sent);
                        sent = bytes;
                        item.Message = "";
                        item.Progress = 100.0 * bytes / file.Length;
                    }), ct);
            }
            catch (ApiFailure e) when (e.Kind == FailureKind.SessionExpired)
            {
                item.SessionUri = null;
                throw new ApiFailure(FailureKind.Transient, e.Message, e);
            }
        }, () =>
        {
            var advanced = sent > sentAtLastFailure;
            sentAtLastFailure = sent;
            return advanced;
        }, ct);

        item.VideoId = result!.VideoId;
        item.SessionUri = item.SessionKey = null;
        save();

        var expected = YouTubeClient.BuildVideo(item).Status.PrivacyStatus;
        return result.PrivacyStatus is { } actual && actual != expected ? $"YouTube set it to {actual}" : "";
    }

    /// <summary>Retries transient failures with growing pauses; progress in between starts the count again.</summary>
    private async Task RetryAsync(UploadItem item, Func<Task> action, Func<bool> madeProgress, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (ApiFailure e) when (e.Kind == FailureKind.Transient)
            {
                if (madeProgress()) attempt = 0;
                if (attempt >= RetrySeconds.Length) throw;
                log?.Invoke($"RETRY {item.FilePath}: {e.Message}");
                item.Message = $"Connection problem, retrying in {RetrySeconds[attempt]} s";
                await _delay(TimeSpan.FromSeconds(RetrySeconds[attempt]), ct);
                item.Message = "";
            }
        }
    }

    /// <summary>
    /// The video details are fixed when a session starts, so a session may be resumed only
    /// if the file, the details and the channel are all unchanged.
    /// </summary>
    private string SessionKeyOf(UploadItem item, long length)
    {
        var text = string.Join('\u001f', api.ChannelId, item.FilePath, length, File.GetLastWriteTimeUtc(item.FilePath).Ticks,
            item.Title, item.Description, item.Visibility, item.PublishAt?.Ticks, item.MadeForKids, NotifySubscribers);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private void OnOwnerThread(Action action)
    {
        if (_context == null) action();
        else _context.Post(_ => action(), null);
    }
}
