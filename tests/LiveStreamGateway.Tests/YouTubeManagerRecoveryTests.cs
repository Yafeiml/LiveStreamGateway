using System.Reflection;

namespace LiveStreamGateway.Tests;

public sealed partial class HuyaRecoveryIntegrationTests
{
    [Theory]
    [InlineData("manual")]
    [InlineData("sleep")]
    [InlineData("http-403")]
    public async Task YouTubeManagerReusesTwoRecoveryStartsThenResetsForTheRightReason(string reset)
    {
        var ct = TestContext.Current.CancellationToken;
        int lookups = 0;
        bool ended = false;
        Task<YouTubeLiveSource> Resolve(ChannelConfig _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lookups++;
            if (ended) throw new InvalidOperationException("Not Live (未开播)：YouTube 直播已结束。");
            // Native HLS goes through production prepare without opening an upstream socket.
            var track = new YouTubeTrack("https://example.invalid/high.m3u8", null, null, "vp9", 3840, 2160, 60, "aac");
            var low = new YouTubeLiveSource(track with { Url = "https://example.invalid/hd.m3u8", Codec = "avc1",
                Width = 1920, Height = 1080 }, null, ["1080p60"], "1080p60", "match");
            return Task.FromResult(new YouTubeLiveSource(track, null, ["2160p60","1080p60"], "2160p60", "match")
                { BroadcastId = "same-event", Alternates = [low] });
        }
        await using var scope = new RecoveryTestScope(resolveYouTube: Resolve);
        var ch = scope.Channel;
        ch.Platform = "youtube";
        ch.Url = "https://www.youtube.com/@event/live";
        var manager = scope.Service;
        Task<YouTubeLiveSource> StartInput() => (Task<YouTubeLiveSource>)PrivateMethod("OpenYouTubeSourceAsync")
            .Invoke(manager, [ch, ct])!;
        var first = await StartInput();
        Assert.False(first.Reused);
        var now = DateTime.UtcNow;
        foreach (string category in new[] { "segment-skip", "large-timestamp-discontinuity" })
        {
            // Same startup/recovery methods used under the per-channel gate, without starting FFmpeg.
            var session = SentinelSession(Guid.NewGuid().ToString("N"), now.AddMinutes(-2));
            var signal = new MediaFaultSignal(ch.Id, session.SessionId, 1, now, MediaFaultKind.SegmentSkip, category, "", true, 1);
            PrivateMethod("PrepareYouTubeRecovery").Invoke(manager, [ch, session, "media-continuity", signal, now]);
            var reopened = await StartInput();
            Assert.True(reopened.Reused);
            Assert.Equal(category == "segment-skip" ? "2160p60" : "1080p60", reopened.Quality);
            now = now.AddMinutes(2);
        }
        Assert.Equal(1, lookups);
        Assert.True(manager.GetYouTubePerformance(ch.Id).Active);
        Assert.Contains("1080p60", manager.GetYouTubePerformance(ch.Id).Reason);

        if (reset == "http-403")
        {
            var session = SentinelSession(Guid.NewGuid().ToString("N"), now.AddMinutes(-2));
            typeof(StreamingSession).GetField("_youtubeHttpDenied", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, true);
            PrivateMethod("PrepareYouTubeRecovery").Invoke(manager, [ch, session, "ffmpeg-exited", null, now]);
            var fresh = await StartInput();
            Assert.False(fresh.Reused);
            Assert.Equal("1080p60", fresh.Quality); // same event, refreshed signatures, no promotion
            Assert.True(manager.GetYouTubePerformance(ch.Id).Active);
            var active = scope.InstallSentinelSession(Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddMinutes(-3));
            typeof(StreamingSession).GetField("_youtubeHttpDenied", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(active, true);
            typeof(StreamingSession).GetField("_outputQuality", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(active, new OutputQualityProbe());
            ended = true;
            bool recovered = await ((Task<bool>)PrivateMethod("TryRecoverChannelAsync")
                .Invoke(manager, [ch, active, "youtube-source-expired", ct, null, null, null])!);
            Assert.True(recovered);
            Assert.Equal(ChannelState.Ended, Globals.GetState(ch.Id));
            Assert.False(manager.GetYouTubePerformance(ch.Id).Active);
        }
        else if (reset == "manual")
        {
            ended = true;
            await manager.RestartChannelAsync(ch.Id);
            Assert.False(manager.GetYouTubePerformance(ch.Id).Active);
            Assert.Equal(ChannelState.Ended, Globals.GetState(ch.Id));
        }
        else
        {
            ch.AutoSleep = true;
            await ((Task)PrivateMethod("StopIdlePlaybackAsync").Invoke(manager, [ch.Id, 60, ct])!);
            Assert.Equal(ChannelState.Sleeping, Globals.GetState(ch.Id));
            Assert.False(manager.GetYouTubePerformance(ch.Id).Active);
            Assert.Equal(1, lookups);
            Assert.Equal("2160p60", (await StartInput()).Quality);
        }
        Assert.Equal(reset == "http-403" ? 3 : 2, lookups);
    }
}
