using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LiveStreamGateway;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace LiveStreamGateway.Tests;

public class HuyaPlaylistDiagnosticsTests
{
    // Deliberately recognizable sensitive fields; every request goes to a stub handler.
    private static readonly Uri Master = new("https://hidden.example/private-name?wsSecret=test-secret");
    private static readonly Uri Child = new("http://192.0.2.1/private-name?wsSecret=test-secret");
    private static readonly DateTime Now = new(2026, 11, 28, 14, 19, 12, DateTimeKind.Utc);

    [Fact]
    public async Task ProductionHandlerFollowsVariantRewritesSegmentsAndFallsBackWithinSixSeconds()
    {
        string id = "playlist-test-" + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(Globals.HLS_FULL_PATH, id);
        string log = Path.Combine(directory, "lifecycle.log");
        var extractor = new HuyaExtractor(null);
        Assert.True(extractor.InstallCandidates(new JsonArray(new JsonObject
        {
            ["sCdnType"] = "TX", ["sHlsUrl"] = "https://tx.huya.com/live",
            ["sStreamName"] = "private-name", ["sHlsAntiCode"] = "fm=dGVzdF8w&ctype=test&fs=1"
        }), "OD"));
        var context = new DefaultHttpContext { RequestAborted = TestContext.Current.CancellationToken };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        int signedMasters = 0;
        bool failChild = false;
        using var http = Client((req, _) =>
        {
            bool isChild = req.RequestUri == Child;
            if (!isChild && req.RequestUri!.Query.Contains("wsSecret=")) signedMasters++;
            return Task.FromResult(new HttpResponseMessage(isChild && failChild
                ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(isChild
                    ? "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:61\n#EXTINF:2,\nsegment.ts\n#EXT-X-ENDLIST"
                    : "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1200000\n" + Child)
            });
        });
        Task<IResult> GetPlaylist() => HuyaPlaylistEndpoint.HandleAsync(id, context, http);
        try
        {
            Directory.CreateDirectory(directory);
            Globals.Extractors[id] = extractor;
            string? playlist = Assert.IsType<ContentHttpResult>(await GetPlaylist()).ResponseContent;
            Assert.Contains("http://192.0.2.1/segment.ts", playlist);
            Assert.DoesNotContain("#EXT-X-ENDLIST", playlist);
            Assert.Equal(playlist, Assert.IsType<ContentHttpResult>(await GetPlaylist()).ResponseContent);
            Assert.Equal(1, signedMasters);
            failChild = true;
            var cache = Globals.M3u8Cache[id];
            cache.FetchedAt = DateTime.UtcNow.AddSeconds(-3);
            Assert.Equal(playlist, Assert.IsType<ContentHttpResult>(await GetPlaylist()).ResponseContent);
            cache.FetchedAt = DateTime.UtcNow.AddSeconds(-7);
            Assert.Equal(502, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await GetPlaylist()).StatusCode);
            Assert.Equal(3, signedMasters);
            string[] history = await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken);
            Assert.Equal(3, history.Length);
            Assert.Contains("stage=child phase=complete result=ok delivery=fresh", history[0]);
            Assert.Contains("stage=child phase=headers result=http-error delivery=stale-cache", history[1]);
            Assert.Contains("stage=child phase=headers result=http-error delivery=bad-gateway", history[2]);
            Assert.All(history, AssertSafe);
        }
        finally
        {
            Globals.M3u8Cache.TryRemove(id, out _);
            Globals.Extractors.TryRemove(id, out _);
            if (Globals.HuyaRefreshLocks.TryRemove(id, out var gate)) gate.Dispose();
            File.Delete(log);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData("rotated-child", 2, 2, 200)]
    [InlineData("media-from-master", 2, 1, 200)]
    [InlineData("persistent-404", 2, 2, 502)]
    [InlineData("invalid-new-variant", 2, 1, 502)]
    [InlineData("usable-cache", 1, 1, 200)]
    [InlineData("master-404", 1, 0, 502)]
    [InlineData("cancel-retry", 2, 2, 499)]
    [InlineData("total-timeout", 2, 2, 502)]
    public async Task MissingVariantRetryKeepsOneBudgetAndPreservesExistingFallback(
        string scenario, int expectedMasters, int expectedChildren, int expectedStatus)
    {
        string id = "huya-missing-variant-" + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(Globals.HLS_FULL_PATH, id);
        string log = Path.Combine(directory, "lifecycle.log");
        var extractor = new HuyaExtractor(null);
        Assert.True(extractor.InstallCandidates(new JsonArray(new JsonObject
        {
            ["sCdnType"] = "TX", ["sHlsUrl"] = "https://tx.huya.com/live",
            ["sStreamName"] = "private-name", ["sHlsAntiCode"] = "fm=dGVzdF8w&ctype=test&fs=1"
        }), "OD"));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var context = new DefaultHttpContext { RequestAborted = cancel.Token };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        int masters = 0, children = 0;
        Uri first = new(Child, "/old.m3u8"), next = new(Child, "/new/live.m3u8");
        const string media = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:78\n#EXTINF:2,\npart.ts";
        using var http = Client(async (req, token) =>
        {
            var uri = req.RequestUri!;
            if (uri != first && uri != next)
            {
                masters++;
                if (scenario == "master-404") return new(HttpStatusCode.NotFound);
                string variant = masters == 1 ? first.AbsoluteUri : next.AbsoluteUri;
                if (masters == 2 && scenario == "invalid-new-variant") variant = "file:///invalid.m3u8";
                return new(HttpStatusCode.OK) { Content = new StringContent(
                    masters == 2 && scenario == "media-from-master" ? media : "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\n" + variant) };
            }
            children++;
            // Each leg fits the client timeout; the two legs together exceed it.
            if (scenario == "total-timeout") await Task.Delay(900, token);
            if (uri == first || scenario == "persistent-404") return new(HttpStatusCode.NotFound);
            if (scenario == "cancel-retry") { await cancel.CancelAsync(); token.ThrowIfCancellationRequested(); }
            return new(HttpStatusCode.OK) { Content = new StringContent(media) };
        });
        if (scenario == "total-timeout") http.Timeout = TimeSpan.FromMilliseconds(1500);
        try
        {
            Directory.CreateDirectory(directory);
            Globals.Extractors[id] = extractor;
            // Exercise both absent and over-age caches. A three-second cache is still usable.
            if (scenario is "rotated-child" or "usable-cache" or "persistent-404")
                Globals.M3u8Cache[id] = new() { Content = "cached", FetchedAt = DateTime.UtcNow.AddSeconds(scenario == "usable-cache" ? -3 : -8) };
            var result = await HuyaPlaylistEndpoint.HandleAsync(id, context, http);
            Assert.Equal(expectedMasters, masters);
            Assert.Equal(expectedChildren, children);
            if (expectedStatus == 200)
            {
                var body = Assert.IsType<ContentHttpResult>(result).ResponseContent;
                if (scenario == "usable-cache") Assert.Equal("cached", body);
                else Assert.Contains(scenario == "rotated-child" ? new Uri(next, "part.ts").AbsoluteUri : "/live/part.ts", body);
            }
            else Assert.Equal(expectedStatus, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
            var history = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
            Assert.Equal(expectedMasters == 2, history.Contains("retry=child-404"));
            if (scenario == "total-timeout") Assert.Contains("result=timeout", history);
            if (scenario == "cancel-retry") Assert.Contains("result=client-cancelled", history);
            AssertSafe(history);
        }
        finally
        {
            Globals.M3u8Cache.TryRemove(id, out _);
            Globals.Extractors.TryRemove(id, out _);
            if (Globals.HuyaRefreshLocks.TryRemove(id, out var gate)) gate.Dispose();
            File.Delete(log);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task MasterAndIpVariantPreserveEffectiveUriAndLogOnlySafeFields()
    {
        using var http = Client((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, req.RequestUri == Master ? Master : Child),
            Content = new StringContent(req.RequestUri == Master
                ? "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1200000\n" + Child
                : "#EXTM3U\n#EXTINF:2,\nprivate-name.ts")
        }));
        var trace = new HuyaPlaylistDiagnostics();
        trace.LockAcquired();
        trace.SetLine("TX");
        var master = await trace.FetchAsync(http, Master, null, TestContext.Current.CancellationToken);
        var child = await trace.FetchAsync(http, Child, master.EffectiveUri, TestContext.Current.CancellationToken);
        Assert.Contains("private-name.ts", child.Content);
        Assert.Equal(Child, child.EffectiveUri);
        trace.Succeeded(DateTime.MinValue, Now);
        Assert.True(trace.WriteLog);
        var line = trace.Format();
        foreach (string field in new[] { "line=TX", "stage=child phase=complete", "masterHttp=200",
                      "childHttp=200", "childTarget=ip", "masterBodyMs=", "childHeadersMs=" })
            Assert.Contains(field, line);
        AssertSafe(line);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChildTimeoutPointsToHeadersOrBodyAndRetainsMasterSuccess(bool headerTimeout)
    {
        using var http = Client(async (req, token) =>
        {
            if (req.RequestUri == Master)
                return new HttpResponseMessage(HttpStatusCode.OK) {Content = new StringContent("#EXTM3U")};
            if (headerTimeout) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new WaitingBody() };
        });
        http.Timeout = TimeSpan.FromMilliseconds(150);
        var trace = new HuyaPlaylistDiagnostics();
        await trace.FetchAsync(http, Master, null, TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            trace.FetchAsync(http, Child, Master, TestContext.Current.CancellationToken));
        Assert.True(trace.UseCachedOnFailure(Now.AddSeconds(-6), Now, false));
        string line = trace.Format();
        Assert.Contains(headerTimeout ? "phase=headers" : "phase=body", line);
        Assert.Contains("stage=child", line);
        Assert.Contains("masterHttp=200", line);
        Assert.Contains(headerTimeout ? "childHttp=-" : "childHttp=200", line);
        Assert.Contains("result=timeout delivery=stale-cache", line);
        AssertSafe(line);
    }

    [Fact]
    public async Task NonSuccessStatusAndOverAgeCacheLeadToBadGateway()
    {
        using var http = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            ReasonPhrase = "test-secret", Content = new StringContent("private-name")
        }));
        var trace = new HuyaPlaylistDiagnostics();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            trace.FetchAsync(http, Master, null, TestContext.Current.CancellationToken));
        Assert.False(trace.UseCachedOnFailure(Now.AddMilliseconds(-6001), Now, false));
        Assert.True(trace.WriteLog);
        Assert.Contains("result=http-error delivery=bad-gateway", trace.Format());
        Assert.Contains("masterHttp=503", trace.Format());
        Assert.Contains("childHttp=-", trace.Format());
        AssertSafe(trace.Format());
    }

    [Fact]
    public async Task CallerCancellingBodyIsDistinctFromUpstreamTimeout()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var body = new WaitingBody();
        using var http = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body }));
        var trace = new HuyaPlaylistDiagnostics();
        var fetch = trace.FetchAsync(http, Master, null, cancel.Token);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        trace.ClientCancelled();
        Assert.True(trace.WriteLog);
        Assert.Contains("stage=master phase=body result=client-cancelled delivery=aborted", trace.Format());
        AssertSafe(trace.Format());
    }

    [Fact]
    public async Task PartialBodyOverLoopbackTimesOutAfterHeadersArrive()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var token = budget.Token;
        var uri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/child.m3u8");
        var trace = new HuyaPlaylistDiagnostics();
        var fetch = trace.FetchAsync(http, uri, Master, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        // Keep the socket connected after a partial HTTP 200 body, as a stalled CDN can do.
        byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 1024\r\n\r\n#EXTM3U\n");
        await stream.WriteAsync(response, token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.False(trace.UseCachedOnFailure(null, Now, false));
        Assert.Contains("stage=child phase=body result=timeout delivery=bad-gateway", trace.Format());
        Assert.Contains("childHttp=200", trace.Format());
    }

    [Fact]
    public void QuickHealthyRequestsAreSampledOncePerMinuteAndFreshCacheIsQuiet()
    {
        var trace = new HuyaPlaylistDiagnostics();
        trace.Succeeded(Now.AddSeconds(-59), Now);
        Assert.False(trace.WriteLog);
        trace.Succeeded(Now.AddSeconds(-60), Now);
        Assert.True(trace.WriteLog);
        trace.UsedFreshCache(TimeSpan.FromMilliseconds(800));
        Assert.False(trace.WriteLog);
    }

    private static void AssertSafe(string line)
    {
        foreach (string value in new[] { "private-name", "test-secret", "wsSecret", "192.0.2.1", "hidden.example" })
            Assert.DoesNotContain(value, line);
    }

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) =>
        new(new StubHandler(reply));

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            reply(request, token);
    }

    private sealed class WaitingBody : HttpContent
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Expected a cancellable read.");
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            Started.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
