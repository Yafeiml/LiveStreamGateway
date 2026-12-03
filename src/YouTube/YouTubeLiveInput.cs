using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;

namespace LiveStreamGateway;

// A live YouTube adaptive URL returns exactly one numbered fragment per request.
// Publish two sliding playlists for this FFmpeg session; only the gateway sees the signed URLs.
internal sealed class YouTubeLiveInput : IDisposable
{
    private static readonly ConcurrentDictionary<string, YouTubeLiveInput> Active = new();
    private static readonly HttpClient MediaClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(3)
    });
    private readonly HttpClient _client;
    private readonly YouTubeTrack _video, _audio;
    private readonly string _key = Guid.NewGuid().ToString("N");
    private readonly long _initialHead;
    private long _videoHead, _audioHead, _checkedAt;
    private readonly double _duration;
    private readonly SemaphoreSlim _refresh = new(1);
    private int _videoStarted, _audioStarted;
    private volatile bool _expired;
    private Action? _onExpired;
    internal bool SourceExpired => _expired;

    private YouTubeLiveInput(HttpClient client, YouTubeLiveSource source, long head, double duration)
    {
        _client = client;
        _video = source.Video;
        _audio = source.Audio!;
        _initialHead = _videoHead = _audioHead = head;
        _duration = duration;
        _checkedAt = Environment.TickCount64;
    }

    internal static async Task<YouTubeLiveSource> PrepareAsync(YouTubeLiveSource source, CancellationToken ct,
        HttpClient? client = null, bool reusingSource = false)
    {
        if (!source.Video.LiveFragments || source.Audio is not { LiveFragments: true } audio) return source;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            client ??= MediaClient;
            var heads = await Task.WhenAll(ReadHead(client, source.Video, timeout.Token), ReadHead(client, audio, timeout.Token));
            long head = Math.Min(heads[0].Sequence, heads[1].Sequence);
            if (Math.Abs(heads[0].Sequence - heads[1].Sequence) > 3 || Math.Abs(heads[0].Duration - heads[1].Duration) > 0.1)
                throw new InvalidDataException();
            await Task.WhenAll(VerifyFragment(client, source.Video, head - 1, timeout.Token),
                VerifyFragment(client, audio, head - 1, timeout.Token));
            return source with { FragmentInput = new(client, source, head, heads[0].Duration) };
        }
        catch (HttpRequestException ex) when (reusingSource &&
            ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
        {
            throw new InvalidOperationException("YouTube 缓存的直播源已失效。");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            return source.Fallback ?? throw new InvalidOperationException("YouTube 自适应直播分片暂不可用。");
        }
    }

    private static async Task VerifyFragment(HttpClient client, YouTubeTrack track, long seq, CancellationToken ct)
    {
        using var response = await Fetch(client, track, seq, ct);
        response.EnsureSuccessStatusCode();
        if (Number(response, "X-Sequence-Num") != seq)
            throw new InvalidDataException();
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        if (await stream.ReadAsync(new byte[1], ct) == 0) throw new InvalidDataException();
    }

    private static async Task<(long Sequence, double Duration)> ReadHead(HttpClient client, YouTubeTrack track, CancellationToken ct)
    {
        using var response = await Fetch(client, track, null, ct);
        response.EnsureSuccessStatusCode();
        long head = Number(response, "X-Head-Seqnum");
        long millis = Number(response, "X-Head-Time-Millis");
        if (head < 1 || millis < 1) throw new InvalidDataException();
        // The head timestamp is the start time of this sequence in the broadcast.
        double duration = Math.Round(millis / (1000.0 * head), 2);
        if (duration is < 0.2 or > 30) throw new InvalidDataException();
        return (head, duration);
    }

    private static long Number(HttpResponseMessage response, string key) =>
        response.Headers.TryGetValues(key, out var values) && long.TryParse(values.FirstOrDefault(),
            NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1;

    private static async Task<HttpResponseMessage> Fetch(HttpClient client, YouTubeTrack track, long? sequence, CancellationToken ct)
    {
        string url = sequence.HasValue ? track.Url + "&sq=" + sequence.Value.ToString(CultureInfo.InvariantCulture) : track.Url;
        using var request = new HttpRequestMessage(sequence == null ? HttpMethod.Head : HttpMethod.Get, url);
        if (track.UserAgent != null) request.Headers.TryAddWithoutValidation("User-Agent", track.UserAgent);
        if (track.Referer != null) request.Headers.TryAddWithoutValidation("Referer", track.Referer);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    internal YouTubeLiveSource Register(YouTubeLiveSource source, int port, Action? onExpired = null)
    {
        _onExpired = onExpired;
        Active[_key] = this;
        string prefix = $"http://127.0.0.1:{port}/youtube-source/{_key}/";
        return source with
        {
            Video = _video with { Url = prefix + "v/stream.m3u8", Referer = null, UserAgent = null },
            Audio = _audio with { Url = prefix + "a/stream.m3u8", Referer = null, UserAgent = null },
            Fallback = null
        };
    }

    public void Dispose()
    {
        Active.TryRemove(_key, out _);
        Interlocked.Exchange(ref _onExpired, null);
    }

    internal static async Task HandleAsync(string key, string track, string file, HttpContext ctx)
    {
        var peer = ctx.Connection.RemoteIpAddress;
        if (peer == null || !IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer)
            || track is not ("a" or "v") || !Active.TryGetValue(key, out var input))
        {
            ctx.Response.StatusCode = 404;
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        ctx.Response.Headers.CacheControl = "no-store";
        try { await input.ServeAsync(track == "v", file, ctx, timeout.Token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone })
            {
                input._expired = true;
                Interlocked.Exchange(ref input._onExpired, null)?.Invoke();
            }
            if (ctx.Response.HasStarted) ctx.Abort();
            else
            {
                ctx.Response.ContentLength = null;
                ctx.Response.ContentType = null;
                ctx.Response.StatusCode = input._expired ? StatusCodes.Status410Gone : StatusCodes.Status502BadGateway;
            }
        }
    }

    private async Task ServeAsync(bool video, string file, HttpContext ctx, CancellationToken ct)
    {
        // A denied signature invalidates both tracks. A manifest refresh must fail too:
        // otherwise the HLS demuxer keeps skipping rejected fragments on the old input.
        if (_expired)
        {
            ctx.Response.StatusCode = StatusCodes.Status410Gone;
            return;
        }
        var track = video ? _video : _audio;
        bool webm = System.Web.HttpUtility.ParseQueryString(new Uri(track.Url).Query)["mime"]?.EndsWith("/webm", StringComparison.Ordinal) == true;
        // Matroska is in the HLS demuxer's standard extension list on both FFmpeg 6 and 9.
        string ext = webm ? ".mkv" : ".mp4";
        if (file == "stream.m3u8")
        {
            bool first = (video ? Interlocked.Exchange(ref _videoStarted, 1) : Interlocked.Exchange(ref _audioStarted, 1)) == 0;
            if (!first) await RefreshAsync(ct);
            // FFmpeg opens video first. Pin both first playlists to the same live edge.
            long head = first ? _initialHead : Math.Min(Interlocked.Read(ref _videoHead), Interlocked.Read(ref _audioHead));
            long start = Math.Max(Math.Max(0, _initialHead - 2), head - 11);
            var list = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
            list.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{(int)Math.Ceiling(_duration)}\n#EXT-X-MEDIA-SEQUENCE:{start}\n");
            for (long n = start; n <= head; n++)
                list.Append(CultureInfo.InvariantCulture, $"#EXTINF:{_duration:F3},\n{n}{ext}\n");
            string playlist = list.ToString();
            ctx.Response.ContentType = "application/vnd.apple.mpegurl";
            ctx.Response.ContentLength = Encoding.UTF8.GetByteCount(playlist);
            await ctx.Response.WriteAsync(playlist, ct);
            return;
        }
        long latest = Math.Max(Interlocked.Read(ref _videoHead), Interlocked.Read(ref _audioHead));
        if (!file.EndsWith(ext, StringComparison.Ordinal) || !long.TryParse(file.AsSpan(0, file.Length - ext.Length),
            NumberStyles.None, CultureInfo.InvariantCulture, out long seq) || seq < Math.Max(0, latest - 45) || seq > latest)
        {
            ctx.Response.StatusCode = 404;
            return;
        }
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await Fetch(_client, track, seq, ct);
                if (response.IsSuccessStatusCode && Number(response, "X-Sequence-Num") == seq)
                {
                    RecordHead(video, Number(response, "X-Head-Seqnum"));
                    ctx.Response.ContentType = (video ? "video/" : "audio/") + (webm ? "webm" : "mp4");
                    ctx.Response.ContentLength = response.Content.Headers.ContentLength;
                    await response.Content.CopyToAsync(ctx.Response.Body, ct);
                    return;
                }
                if (!response.IsSuccessStatusCode && !IsTransient(response.StatusCode))
                    response.EnsureSuccessStatusCode();
                if (attempt == 2) throw new InvalidDataException();
            }
            catch (Exception ex) when (attempt < 2 && !ct.IsCancellationRequested && !ctx.Response.HasStarted &&
                (ex is IOException || ex is HttpRequestException network && IsTransient(network.StatusCode)))
            {
                // Once Kestrel has sent media bytes the outer handler must abort rather than append a duplicate fragment.
                ctx.Response.ContentLength = null;
                ctx.Response.ContentType = null;
            }
            await Task.Delay(attempt == 0 ? 200 : 500, ct);
        }
    }

    private static bool IsTransient(HttpStatusCode? code) =>
        code is null or HttpStatusCode.TooManyRequests or HttpStatusCode.NotFound || (int?)code is >= 500 and <= 599;

    private void RecordHead(bool video, long value)
    {
        ref long head = ref (video ? ref _videoHead : ref _audioHead);
        long old;
        do { old = Interlocked.Read(ref head); }
        while (value > old && Interlocked.CompareExchange(ref head, value, old) != old);
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            if (Environment.TickCount64 - _checkedAt < _duration * 750) return;
            var heads = await Task.WhenAll(ReadHead(_client, _video, ct), ReadHead(_client, _audio, ct));
            RecordHead(true, heads[0].Sequence);
            RecordHead(false, heads[1].Sequence);
            _checkedAt = Environment.TickCount64;
        }
        finally { _refresh.Release(); }
    }
}
