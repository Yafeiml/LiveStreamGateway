using System.Diagnostics;
using System.Net.Sockets;

namespace LiveStreamGateway;

// One production playlist refresh. Only fixed labels, numbers and the known CDN code
// are formatted for disk. URI, response body and exception text can all contain signatures.
internal sealed class HuyaPlaylistDiagnostics
{
    private sealed class FetchTiming
    {
        internal int? HttpStatus;
        internal long HeadersMs;
        internal long BodyMs;
        internal string Format(string prefix) =>
            $"{prefix}Http={HttpStatus?.ToString() ?? "-"} {prefix}HeadersMs={HeadersMs} {prefix}BodyMs={BodyMs}";
    }

    private readonly long _started = Stopwatch.GetTimestamp();
    private FetchTiming? _master, _child;
    private string _line = "unknown", _childTarget = "none";
    private string _stage = "queue", _phase = "wait", _result = "ok", _delivery = "fresh";
    private const int SlowRefreshMs = 2000;
    private long _queueMs;
    private long? _cacheAgeMs;
    internal bool WriteLog { get; private set; }

    internal void LockAcquired()
    {
        _queueMs = ElapsedMs(_started);
        _stage = "local";
        _phase = "prepare";
    }

    internal void SetLine(string? cdn) =>
        _line = cdn is "TX" or "AL" or "HW" or "HS" ? cdn : "other";

    internal async Task<(string Content, Uri EffectiveUri)> FetchAsync(
        HttpClient client, Uri uri, Uri? masterUri, CancellationToken clientAborted)
    {
        var timing = new FetchTiming();
        if (masterUri == null)
        {
            _stage = "master";
            _master = timing;
        }
        else
        {
            _stage = "child";
            _child = timing;
            _childTarget = uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 ? "ip" :
                uri.GetLeftPart(UriPartial.Authority).Equals(masterUri.GetLeftPart(UriPartial.Authority),
                    StringComparison.OrdinalIgnoreCase) ? "same-origin" : "other-origin";
        }
        _phase = "headers";
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        // ResponseHeadersRead ends HttpClient.Timeout at the headers. Carry the same
        // per-request deadline into the body so a stalled body releases the refresh gate.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(clientAborted);
        deadline.CancelAfter(client.Timeout);
        long started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            timing.HeadersMs = ElapsedMs(started);
            timing.HttpStatus = (int)response.StatusCode;
            response.EnsureSuccessStatusCode();
            _phase = "body";
            started = Stopwatch.GetTimestamp();
            string content = await response.Content.ReadAsStringAsync(deadline.Token);
            timing.BodyMs = ElapsedMs(started);
            _phase = "validate";
            return (content, response.RequestMessage?.RequestUri ?? uri);
        }
        catch (Exception ex)
        {
            if (_phase == "body") timing.BodyMs = ElapsedMs(started);
            else timing.HeadersMs = ElapsedMs(started);
            _result = ex switch
            {
                _ when clientAborted.IsCancellationRequested => "client-cancelled",
                OperationCanceledException or TimeoutException => "timeout",
                _ when ex.GetBaseException() is SocketException { SocketErrorCode: SocketError.TimedOut } => "timeout",
                HttpRequestException { StatusCode: not null } => "http-error",
                _ => "read-error"
            };
            throw;
        }
    }

    internal void ClientCancelled()
    {
        if (_stage == "queue") _queueMs = ElapsedMs(_started);
        _result = "client-cancelled";
        _delivery = "aborted";
        WriteLog = true;
    }

    internal bool UseCachedOnFailure(DateTime? fetchedAt, DateTime now, bool invalidPlaylist)
    {
        if (invalidPlaylist) _result = "invalid-playlist";
        else if (_result == "ok") _result = "local-error";
        var age = now - fetchedAt;
        _cacheAgeMs = age.HasValue ? (long)age.Value.TotalMilliseconds : null;
        bool usable = age.HasValue && age.Value >= TimeSpan.Zero &&
            age.Value.TotalSeconds <= Globals.HUYA_STALE_CACHE_MAX_SECONDS;
        _delivery = usable ? "stale-cache" : "bad-gateway";
        WriteLog = true;
        return usable;
    }

    internal void Succeeded(DateTime previousLog, DateTime now)
    {
        _phase = "complete";
        WriteLog = ElapsedMs(_started) >= SlowRefreshMs || now - previousLog >= TimeSpan.FromMinutes(1);
    }

    internal void UsedFreshCache(TimeSpan age)
    {
        _delivery = "fresh-cache";
        _cacheAgeMs = (long)age.TotalMilliseconds;
        _phase = "complete";
        WriteLog = _queueMs >= SlowRefreshMs;
    }

    internal string Format() =>
        $"line={_line} stage={_stage} phase={_phase} result={_result} delivery={_delivery} queueMs={_queueMs} " +
        $"totalMs={ElapsedMs(_started)} cacheAgeMs={_cacheAgeMs?.ToString() ?? "-"} " +
        $"{_master?.Format("master") ?? "masterHttp=-"} childTarget={_childTarget} " +
        $"{_child?.Format("child") ?? "childHttp=-"}";

    private static long ElapsedMs(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
