using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace LiveStreamGateway.Tests;

public class YouTubeLiveInputTests
{
    private static YouTubeLiveSource MakeSource()
    {
        var video = new YouTubeTrack("https://cdn.googlevideo.com/videoplayback?id=live&mime=video%2Fwebm", null, null,
            "vp9", 3840, 2160, 60, null, LiveFragments: true);
        var audio = video with { Url = video.Url.Replace("video%2Fwebm", "audio%2Fmp4"), Codec = "aac" };
        return new(video, audio, ["2160p60", "1080p60"], "2160p60", null)
        {
            Fallback = new(video with { Url = "https://cdn.googlevideo.com/hd.m3u8", LiveFragments = false },
                null, ["1080p60"], "1080p60", null)
        };
    }

    private sealed class Cdn : HttpMessageHandler
    {
        public bool RejectAudio, WrongSequence;
        public long Head = 300;
        public Action<HttpResponseMessage>? OnFragment;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            var response = new HttpResponseMessage(RejectAudio && q["mime"] == "audio/mp4" && req.Method == HttpMethod.Get
                ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
            response.Headers.Add("X-Head-Seqnum", Head.ToString());
            response.Headers.Add("X-Head-Time-Millis", (Head * 5000).ToString());
            response.Headers.Add("X-Sequence-Num", WrongSequence ? "1" : q["sq"] ?? "300");
            response.Content = new ByteArrayContent([0x1a, 0x45]);
            if (req.Method == HttpMethod.Get) OnFragment?.Invoke(response);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task ReusedFragmentsGetNewLoopbackKeysAndForbiddenMediaRenewsMetadataOnce()
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        var cache = new YouTubeSourceCache("channel");
        var ct = TestContext.Current.CancellationToken;
        int resolutions = 0;
        Task<YouTubeLiveSource> Resolve()
        {
            resolutions++;
            cdn.RejectAudio = false;
            return Task.FromResult(MakeSource());
        }
        Task<YouTubeLiveSource> Open() => cache.OpenAsync(DateTime.UtcNow, Resolve,
            (s, reused) => YouTubeLiveInput.PrepareAsync(s, ct, client, reusingSource: reused), ct);
        var first = await Open();
        using var lease1 = Assert.IsType<YouTubeLiveInput>(first.FragmentInput);
        var firstLocal = lease1.Register(first, 9898);
        var second = await Open();
        using var lease2 = Assert.IsType<YouTubeLiveInput>(second.FragmentInput);
        var secondLocal = lease2.Register(second, 9898);
        Assert.NotEqual(firstLocal.Video.Url, secondLocal.Video.Url);
        Assert.Equal(1, resolutions);

        cdn.RejectAudio = true;
        var renewed = await Open();
        using var lease3 = Assert.IsType<YouTubeLiveInput>(renewed.FragmentInput);
        Assert.Equal(2, resolutions);
        Assert.False(renewed.Reused);
    }

    private sealed class ResponseFeature(MemoryStream output) : HttpResponseFeature
    {
        public override bool HasStarted => output.Length != 0;
    }

    private static async Task<(string Key, YouTubeLiveInput Lease)> RegisterInput(HttpClient client, Action? onExpired = null)
    {
        var source = await YouTubeLiveInput.PrepareAsync(MakeSource(), TestContext.Current.CancellationToken, client);
        var input = Assert.IsType<YouTubeLiveInput>(source.FragmentInput);
        return (new Uri(input.Register(source, 9898, onExpired).Video.Url).Segments[2].TrimEnd('/'), input);
    }

    private static async Task<(int Code, string Body)> Request(string key, string lane, string file, bool local = true,
        CancellationToken? ct = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = local ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
        ctx.RequestAborted = ct ?? TestContext.Current.CancellationToken;
        using var buffer = new MemoryStream();
        ctx.Features.Set<IHttpResponseFeature>(new ResponseFeature(buffer));
        ctx.Response.Body = buffer;
        await YouTubeLiveInput.HandleAsync(key, lane, file, ctx);
        return (ctx.Response.StatusCode, System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }

    [Fact]
    public async Task SlidingWindowCoversTwelveFragmentsWithoutMovingEitherTracksInitialEdge()
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        var (key, lease) = await RegisterInput(client);
        using var input = lease;
        var firstVideo = await Request(key, "v", "stream.m3u8");
        cdn.Head = 325;
        await Request(key, "v", "300.mkv");
        await Request(key, "a", "300.mp4");
        var firstAudio = await Request(key, "a", "stream.m3u8");
        Assert.StartsWith("#EXTM3U", firstVideo.Body);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:298\n", firstVideo.Body);
        Assert.Equal(3, firstVideo.Body.Split("#EXTINF:").Length - 1);
        Assert.Equal(firstVideo.Body.Replace(".mkv", ".mp4"), firstAudio.Body);
        var current = await Request(key, "v", "stream.m3u8");
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:314\n", current.Body);
        Assert.Equal(12, current.Body.Split("#EXTINF:").Length - 1);
        Assert.EndsWith("325.mkv\n", current.Body);
    }

    [Theory]
    [InlineData("404")]
    [InlineData("429")]
    [InlineData("503")]
    [InlineData("sequence")]
    [InlineData("network")]
    [InlineData("io")]
    public async Task RetriesTransientFailuresAndWritesOnlyTheRequestedFragment(string failure)
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        var (key, lease) = await RegisterInput(client);
        using var input = lease;
        int calls = 0;
        cdn.OnFragment = response =>
        {
            if (++calls == 3) return;
            switch (failure)
            {
                case "network": throw new HttpRequestException();
                case "io": throw new IOException();
                case "sequence":
                    response.Headers.Remove("X-Sequence-Num");
                    response.Headers.Add("X-Sequence-Num", "1");
                    break;
                default: response.StatusCode = (HttpStatusCode)int.Parse(failure); break;
            }
        };
        Assert.Equal((200, "\u001aE"), await Request(key, "v", "299.mkv"));
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(410, 1)]
    [InlineData(404, 3)]
    public async Task PermanentFailuresReturnImmediatelyAndTransientRetriesAreBounded(int status, int expected)
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        int wakeups = 0;
        var (key, lease) = await RegisterInput(client, () => Interlocked.Increment(ref wakeups));
        using var input = lease;
        var (otherKey, otherLease) = await RegisterInput(client, () => Interlocked.Increment(ref wakeups));
        using var otherInput = otherLease;
        int calls = 0;
        cdn.OnFragment = response => { calls++; response.StatusCode = (HttpStatusCode)status; };
        int expectedCode = status == 404 ? 502 : 410;
        Assert.Equal((expectedCode, ""), await Request(key, "v", "299.mkv"));
        if (expectedCode == 410)
        {
            Assert.Equal((410, ""), await Request(key, "a", "299.mp4"));
            Assert.Equal((410, ""), await Request(key, "v", "stream.m3u8"));
            Assert.Equal((410, ""), await Request(key, "a", "stream.m3u8"));
        }
        Assert.Equal(expected, calls);
        Assert.Equal(expectedCode == 410, input.SourceExpired);
        Assert.Equal(expectedCode == 410 ? 1 : 0, wakeups);
        cdn.OnFragment = null;
        Assert.False(otherInput.SourceExpired);
        Assert.Equal((200, "\u001aE"), await Request(otherKey, "v", "299.mkv"));
    }

    private sealed class InterruptedBody : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[] { 0x41 });
            throw new IOException();
        }
        protected override bool TryComputeLength(out long length) { length = 2; return true; }
    }

    [Fact]
    public async Task InterruptedResponseNeverAppendsAnotherCopyAfterBytesWereSent()
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        var (key, lease) = await RegisterInput(client);
        using var input = lease;
        int calls = 0;
        cdn.OnFragment = response => { calls++; response.Content = new InterruptedBody(); };
        Assert.Equal("A", (await Request(key, "v", "299.mkv")).Body);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RequestCancellationStopsFragmentBackoff()
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        var (key, lease) = await RegisterInput(client);
        using var input = lease;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int calls = 0;
        cdn.OnFragment = response => { calls++; response.StatusCode = HttpStatusCode.ServiceUnavailable; cancellation.Cancel(); };
        Assert.Equal((502, ""), await Request(key, "v", "299.mkv", ct: cancellation.Token));
        Assert.Equal(1, calls);
    }

    private sealed class StalledBody(TaskCompletionSource reading) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            reading.SetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }
        protected override bool TryComputeLength(out long length) { length = 100; return true; }
    }

    [Fact]
    public async Task CancellingAnUpstreamBodyReadClearsThePendingMediaHeaders()
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        var (key, lease) = await RegisterInput(client);
        using var input = lease;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cdn.OnFragment = response => response.Content = new StalledBody(reading);
        var ctx = new DefaultHttpContext { RequestAborted = cancellation.Token };
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        var pending = YouTubeLiveInput.HandleAsync(key, "v", "299.mkv", ctx);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await pending.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(502, ctx.Response.StatusCode);
        Assert.Null(ctx.Response.ContentLength);
        Assert.Null(ctx.Response.ContentType);
        Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task BothTracksStartAtTheSameSequenceAndOnlyServeExpectedFragments()
    {
        var cdn = new Cdn();
        using var client = new HttpClient(cdn);
        var parsed = await YouTubeLiveInput.PrepareAsync(MakeSource(), TestContext.Current.CancellationToken, client);
        using var input = Assert.IsType<YouTubeLiveInput>(parsed.FragmentInput);
        var local = input.Register(parsed, 9898);
        var key = new Uri(local.Video.Url).AbsolutePath.Split('/')[2];
        var (_, video) = await Request(key, "v", "stream.m3u8");
        var (_, audio) = await Request(key, "a", "stream.m3u8");
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:298", video);
        Assert.Equal(video.Replace(".mkv", ".mp4"), audio);
        Assert.DoesNotContain("googlevideo", video);
        Assert.Equal(200, (await Request(key, "v", "299.mkv")).Code);
        Assert.Equal(404, (await Request(key, "a", "199.mp4")).Code);
        Assert.Equal(404, (await Request(key, "a", "299.mp4", local: false)).Code);
        cdn.WrongSequence = true;
        Assert.Equal(502, (await Request(key, "a", "299.mp4")).Code);
        input.Dispose();
        Assert.Equal(404, (await Request(key, "v", "stream.m3u8")).Code);
    }

    [Fact]
    public async Task FallsBackWhenMediaGetsDeniedDespiteSuccessfulHead()
    {
        using var client = new HttpClient(new Cdn { RejectAudio = true });
        var source = MakeSource();
        Assert.Same(source.Fallback, await YouTubeLiveInput.PrepareAsync(source, TestContext.Current.CancellationToken, client));
    }
}
