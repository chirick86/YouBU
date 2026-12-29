using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Google;
using Google.Apis.Json;
using Google.Apis.Requests;
using Google.Apis.Util;
using Google.Apis.YouTube.v3.Data;

namespace YouBU;

/// <summary>
/// Sends a file to an open resumable session as one continuous request. The Google library sends it in chunks
/// and waits for the server after each of them, which left the line idle for most of the time.
/// After a break the server still knows how much it has received, so nothing is lost by not using chunks.
/// HTTP/3 is tried first, as browsers do: YouTube takes a single stream noticeably faster over it than over TCP.
/// </summary>
public sealed class ResumableSender : IDisposable
{
    // A write to a QUIC stream completes only when the server has confirmed it, so small writes would bring the pauses back.
    private const int QuicBuffer = 16 << 20, TcpBuffer = 1 << 20;
    private static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(3);

    private readonly HttpClient _tcp;
    private readonly HttpClient? _quic;
    private bool _useQuic;

    /// <summary>Handlers are given only by tests; without a second one HTTP/3 is not tried there.</summary>
    public ResumableSender(HttpMessageHandler? tcp = null, HttpMessageHandler? quic = null)
    {
        // A big file takes hours, so there is no overall timeout; stalls are detected separately.
        _tcp = new HttpClient(tcp ?? new SocketsHttpHandler { ConnectCallback = ConnectAsync }) { Timeout = Timeout.InfiniteTimeSpan };
        // YOUBU_HTTP3=0 switches HTTP/3 off, to compare speeds or to work around a bad network.
        if (tcp != null && quic == null || Environment.GetEnvironmentVariable("YOUBU_HTTP3") == "0") return;
        _quic = new HttpClient(quic ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        _useQuic = true;
    }

    /// <param name="ask">Ask the server first how much it already has.</param>
    public async Task<Video> SendAsync(Uri session, Stream file, bool ask, Action<long> onProgress, CancellationToken ct)
    {
        long offset = 0;
        while (true)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallLimit);

            var progressed = false;
            using var request = new HttpRequestMessage(HttpMethod.Put, session);
            if (_useQuic) (request.Version, request.VersionPolicy) = (HttpVersion.Version30, HttpVersionPolicy.RequestVersionExact);
            if (ask)
            {
                request.Content = new ByteArrayContent([]);
                request.Content.Headers.ContentRange = new ContentRangeHeaderValue(file.Length);
            }
            else
            {
                file.Position = offset;
                var body = new ProgressStream(file, sent => { progressed = true; stall.CancelAfter(StallLimit); onProgress(sent); });
                request.Content = new StreamContent(body, _useQuic ? QuicBuffer : TcpBuffer);
                request.Content.Headers.ContentLength = file.Length - offset;
                request.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, file.Length - 1, file.Length);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            }

            HttpResponseMessage answer;
            try
            {
                answer = await (_useQuic ? _quic! : _tcp).SendAsync(request, stall.Token);
            }
            catch (HttpRequestException) when (_useQuic && !progressed)
            {
                _useQuic = false; // Blocked by the network or not supported by this Windows.
                continue;
            }
            using var response = answer;
            var text = await response.Content.ReadAsStringAsync(stall.Token);
            if (response.IsSuccessStatusCode) return NewtonsoftJsonSerializer.Instance.Deserialize<Video>(text);
            if (response.StatusCode != HttpStatusCode.PermanentRedirect) throw ToException(response, text);

            // 308 means "incomplete"; the Range header tells what has been stored.
            var stored = ReceivedBytes(response);
            if (!ask && stored <= offset) throw new IOException("The server did not accept the data.");
            offset = stored;
            ask = false;
            onProgress(offset);
        }
    }

    private static long ReceivedBytes(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Range", out var values) && long.TryParse(values.First().Split('-').Last(), out var last) ? last + 1 : 0;

    private static GoogleApiException ToException(HttpResponseMessage response, string text)
    {
        RequestError? error = null;
        try { error = NewtonsoftJsonSerializer.Instance.Deserialize<StandardResponse<object>>(text)?.Error; }
        catch (Newtonsoft.Json.JsonException) { } // Not every error has a JSON body.
        return new GoogleApiException("youtube", error?.Message ?? $"The server answered {(int)response.StatusCode}.")
        {
            HttpStatusCode = response.StatusCode,
            Error = error,
        };
    }

    /// <summary>A larger socket buffer keeps the line full on connections with a high latency.</summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendBufferSize = 4 << 20 };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _tcp.Dispose();
        _quic?.Dispose();
    }

    /// <summary>Read-only view that reports the position at most ten times a second. Leaves the file open.</summary>
    private sealed class ProgressStream(Stream inner, Action<long> report) : Stream
    {
        private readonly Stopwatch _sinceReport = Stopwatch.StartNew();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var count = await inner.ReadAsync(buffer, ct);
            if (_sinceReport.ElapsedMilliseconds >= 100 || inner.Position == inner.Length)
            {
                _sinceReport.Restart();
                report(inner.Position);
            }
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
