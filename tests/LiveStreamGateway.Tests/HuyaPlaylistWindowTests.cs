using System.Net;
using System.Text.Json.Nodes;
using LiveStreamGateway;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace LiveStreamGateway.Tests;

public class HuyaPlaylistWindowTests
{
    private static readonly Uri Origin = new("https://tx.huya.com/test.m3u8");

    private static string Window(long sequence, params (int Second, double Length)[] entries) =>
        "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-ALLOW-CACHE:YES\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:" +
        sequence + "\n" + string.Join('\n', entries.Select((e, i) => FormattableString.Invariant(
            $"#EXT-X-PROGRAM-DATE-TIME:2026-11-30T20:56:{e.Second:D2}+08:00\n#EXTINF:{e.Length:F3}, no desc\ns-{sequence + i}.ts")));

    private static M3u8CacheEntry Cache(string playlist, HuyaPlaylistWindow? published = null) => new()
    {
        RawContent = playlist, Snapshot = HlsPlaylistContinuity.Parse(playlist, Origin), HuyaWindow = published
    };

    private static HuyaPlaylistWindow? Select(M3u8CacheEntry previous, string raw, int elapsedMs = 2000)
    {
        var current = HlsPlaylistContinuity.Parse(raw, Origin);
        return HuyaPlaylistWindow.Select(previous, current, raw, TimeSpan.FromMilliseconds(elapsedMs));
    }

    // Shift the 21:54:09 fixture within a minute: old media ends at :17.234 and the
    // next candidate begins at :25. The old media was already 3.893s old on arrival.
    private static M3u8CacheEntry CacheBeforeForwardGap()
    {
        var cache = Cache(Window(8000, (11, 1), (13, 1.766), (15, 2.234)), new(7995));
        cache.FetchedAt = new DateTime(2026, 11, 30, 12, 56, 21, 127, DateTimeKind.Utc);
        return cache;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdvancingNaturalObservationsConfirmShortForwardGap(bool touchingOnly)
    {
        var cache = CacheBeforeForwardGap();
        string first = Window(100, (25, 2));
        Assert.Null(Select(cache, first, 4769));
        Assert.Null(Select(cache, first, 5124));
        string second = touchingOnly ? Window(101, (27, 1)) : Window(100, (25, 2), (27, 1));
        var aligned = Assert.IsType<HuyaPlaylistWindow>(Select(cache, second, 7900));
        Assert.True(aligned.ConfirmedForward);
        string output = aligned.Apply(second, touchingOnly ? 101 : 100);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:7998", output);
        Assert.Contains("#EXT-X-DISCONTINUITY", output);
        Assert.Contains("s-101.ts", output);
        Assert.Equal(!touchingOnly, output.Contains("s-100.ts"));
    }

    [Fact]
    public void RepeatedWindowDoesNotAgeIntoFastPathAndConflictingObservationsAreNotEvidence()
    {
        var cache = CacheBeforeForwardGap();
        string first = Window(100, (25, 2));
        Assert.Null(Select(cache, first, 4769));
        // At 7.2s even the raw one-window gap is now within the 1s wall-clock tolerance.
        Assert.Null(Select(cache, first.Replace(".ts", ".ts?refreshed=1"), 7200));
        Assert.Null(Select(cache, Window(100, (25, 1), (27, 1)), 7200));
        Assert.Null(Select(cache, Window(102, (27, 1)), 7200));
        Assert.Null(Select(cache, Window(101, (26, 1)), 7200));
        Assert.Null(Select(cache, Window(100, (25, 2), (33, 1)), 7200)); // future PDT
        Assert.Null(Select(cache, Window(100, (25, 2), (27, 1)).Replace(".ts", ".m4s"), 7200));
        Assert.Null(Select(cache, Window(99, (10, 2)), 7200));
    }

    [Fact]
    public void LaterWindowFromDifferentEdgeCanStillTakeTheOriginalFastPath()
    {
        var cache = CacheBeforeForwardGap();
        Assert.Null(Select(cache, Window(100, (25, 1)), 4769));
        Assert.Null(Select(cache, Window(100, (27, 1)), 9300)); // reused number, contradictory PDT
        Assert.Null(Select(cache, Window(6000, (25, 1)), 7200)); // same media with a new number
        var fresh = Assert.IsType<HuyaPlaylistWindow>(Select(cache, Window(6000, (27, 1)), 9300));
        Assert.False(fresh.ConfirmedForward);
        Assert.Equal(7998, fresh.Base);
    }

    [Fact]
    public void UnusableFutureCandidateCanBeReplacedByADifferentLiveWindow()
    {
        var cache = CacheBeforeForwardGap();
        Assert.Null(Select(cache, Window(3000, (27, 2)), 3000)); // future at first sight
        Assert.Null(Select(cache, Window(3000, (27, 2)), 9300)); // waiting cannot validate the same fragment
        cache = CacheBeforeForwardGap();
        Assert.Null(Select(cache, Window(3000, (27, 2)), 3000));
        Assert.Null(Select(cache, Window(100, (25, 2)), 4769));
        var advanced = Assert.IsType<HuyaPlaylistWindow>(Select(cache, Window(100, (25, 2), (27, 1)), 6670));
        Assert.True(advanced.ConfirmedForward);
    }

    [Fact]
    public void ConfirmationKeepsOriginalGapLimitAndRequiresLiveTimestampsAndAnInTimeFirstObservation()
    {
        var cache = CacheBeforeForwardGap();
        Assert.Null(Select(cache, Window(100, (25, 3)), 4769));
        // It is adjacent to the candidate, but the only media still public starts
        // 10.766s after the original accepted window. Do not synthesize the missing piece.
        Assert.Null(Select(cache, Window(101, (28, 3)), 7900));

        cache = CacheBeforeForwardGap();
        string first = Window(100, (25, 2)), second = Window(100, (25, 2), (27, 1));
        Assert.Null(Select(cache, first, 6500));  // first refusal was outside the 6s hold
        Assert.Null(Select(cache, second, 6670)); // no confirmation or independent clock agreement
        foreach (int shift in new[] { -3, 20 })
        {
            cache = CacheBeforeForwardGap();
            cache.FetchedAt = cache.FetchedAt.AddSeconds(shift);
            Assert.Null(Select(cache, first, 4769));
            Assert.Null(Select(cache, second, 7900));
        }
    }

    [Fact]
    public void DifferentEdgeSequencesSharingOneTimedSegmentPublishOnlyNewMedia()
    {
        const long first = 1796043061, second = 1796026003;
        var prior = Cache(Window(first, (31, 3), (34, 3), (36, 2.35)));
        string incoming = Window(second, (36, 2.35), (40, 3.65), (43, 3));
        var mapped = Assert.IsType<HuyaPlaylistWindow>(Select(prior, incoming));
        string output = mapped.Apply(incoming, second);
        Assert.True(mapped.Rebased);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:" + (first + 3), output);
        Assert.DoesNotContain("20:56:36", output);
        Assert.DoesNotContain($"s-{second}.ts", output);
        Assert.Contains($"s-{second + 1}.ts", output);
        Assert.Contains("#EXT-X-DISCONTINUITY\n#EXTINF:3.650", output);

        string next = Window(second + 1, (40, 3.65), (43, 3), (46, 3));
        var continued = Assert.IsType<HuyaPlaylistWindow>(Select(Cache(incoming, mapped), next));
        Assert.False(continued.Rebased);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:" + (first + 3), continued.Apply(next, second + 1));
        Assert.Contains($"s-{second + 3}.ts", continued.Apply(next, second + 1));

        string originalEdge = Window(first + 4, (43, 3), (46, 3), (49, 3));
        var resumed = Assert.IsType<HuyaPlaylistWindow>(Select(Cache(next, continued), originalEdge));
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:" + (first + 6), resumed.Apply(originalEdge, first + 4));
        Assert.DoesNotContain("20:56:43", resumed.Apply(originalEdge, first + 4));
    }

    [Fact]
    public void AmbiguousOverlapsWaitButAnEntirelyNewWindowCanContinue()
    {
        var prior = Cache(Window(8000, (44, 3), (47, 3)));
        Assert.Null(Select(prior, Window(2100, (41, 3), (44, 3))));
        // Same PDT with a different segment duration is not an anchor.
        Assert.Null(Select(prior, Window(2103, (47, 1), (49, 3))));
        string split = Window(2103, (47, 1), (49, 3), (52, 3));
        var suffix = Assert.IsType<HuyaPlaylistWindow>(Select(prior, split));
        string tail = suffix.Apply(split, 2103);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:8002", tail);
        Assert.DoesNotContain("20:56:49", tail);
        Assert.Contains("20:56:52", tail);
        Assert.Null(Select(Cache(split, suffix), Window(9990, (54, 3)).Replace("PROGRAM-DATE-TIME:", "unknown:")));
        var overlapping = Cache(Window(8000, (43, 4), (44, 1)));
        string changed = Window(100, (44, 2), (45, 2), (47, 3));
        var safe = Assert.IsType<HuyaPlaylistWindow>(Select(overlapping, changed));
        Assert.DoesNotContain("20:56:45", safe.Apply(changed, 100));
        var next = Window(2105, (50, 3), (53, 3));
        var accepted = Assert.IsType<HuyaPlaylistWindow>(Select(prior, next));
        Assert.Equal(8002, accepted.Base);
        Assert.Contains("#EXT-X-DISCONTINUITY", accepted.Apply(next, 2105));
        Assert.Null(Select(prior, next.Replace("#EXT-X-VERSION:3", "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"")));

        var normalLoss = Assert.IsType<HuyaPlaylistWindow>(Select(prior, Window(8004, (56, 3))));
        Assert.False(normalLoss.Rebased);
        Assert.Equal(8004, normalLoss.Base);
    }

    [Fact]
    public void LateRefreshWithAProvenForwardGapPublishesTheRealSegmentAtTheNextSequence()
    {
        // Same clock times and durations as the 21:26:23 maxixi response. The prior
        // window's furthest media end is :16 even though the last listed segment ends at :15.
        const long oldSequence = 1796038741, newSequence = 1796045183;
        var prior = Cache(Window(oldSequence, (10, 1), (13, 3), (14, 1)));
        const string realUri = "https://media.example.invalid/live/part.ts?test=fixture";
        string next = Window(newSequence, (23, 3)).Replace($"s-{newSequence}.ts", realUri);
        var accepted = Assert.IsType<HuyaPlaylistWindow>(Select(prior, next, 6497));
        var result = accepted.Apply(next, newSequence);
        Assert.Equal(oldSequence + 3, accepted.Base);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:1796038744", result);
        Assert.Contains("#EXT-X-DISCONTINUITY\n#EXTINF:3.000, no desc\n" + realUri, result);
        Assert.Single(result.Split('\n'), line => line.StartsWith("https://", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(23, -1000)]
    [InlineData(23, 5999)]  // source advanced more than the measured wall time + 1 second
    [InlineData(23, 8001)]
    [InlineData(23, 10500)]
    [InlineData(27, 10000)] // 11-second source gap is beyond the hard limit
    public void LateRefreshRejectsUncorroboratedClockOrExcessiveGap(int second, int elapsedMs)
    {
        var prior = Cache(Window(8000, (10, 1), (13, 3), (14, 1)));
        Assert.Null(Select(prior, Window(100, (second, 3)), elapsedMs));
    }

    [Fact]
    public void LateRefreshRequiresBothWindowsToBeEntirelyTimedClearTsAndNonoverlapping()
    {
        string prior = Window(8000, (10, 1), (13, 3), (14, 1));
        string next = Window(100, (23, 3));
        foreach (var unsupported in new Func<string, string>[] {
            text => text.Replace(".ts", ".m4s?file=x.ts"),
            text => text.Replace("#EXT-X-VERSION:3", "#EXT-X-BYTERANGE:123@0"),
            text => text.Replace("#EXT-X-PROGRAM-DATE-TIME:", "#MISSING-TIME:") })
        {
            Assert.Null(Select(Cache(unsupported(prior)), next, 6497));
            Assert.Null(Select(Cache(prior), unsupported(next), 6497));
        }
        // Ambiguous overlap cannot justify extending the short existing bridge.
        Assert.Null(Select(Cache(prior), Window(100, (14, 2), (23, 3)), 6497));
    }

    [Fact]
    public async Task RejectedResponsesDoNotRefreshTheCacheOrReachTheRunningFfmpeg()
    {
        string id = "huya-window-test-" + Guid.NewGuid().ToString("N");
        var extractor = new HuyaExtractor(null);
        Assert.True(extractor.InstallCandidates(new JsonArray(new JsonObject
        {
            ["sCdnType"] = "TX", ["sHlsUrl"] = "https://tx.huya.com/live", ["sStreamName"] = "test",
            ["sHlsAntiCode"] = "fm=dGVzdF8w&ctype=test&fs=1"
        }), "OD"));
        var ctx = new DefaultHttpContext { RequestAborted = TestContext.Current.CancellationToken };
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        var handler = new Reply { Body = Window(9000, (31, 3), (34, 3)) };
        using var client = new HttpClient(handler);
        var directory = Path.Combine(Globals.HLS_FULL_PATH, id);
        try
        {
            Directory.CreateDirectory(directory);
            Globals.Extractors[id] = extractor;
            Task<IResult> Fetch() => HuyaPlaylistEndpoint.HandleAsync(id, ctx, client);
            var first = Assert.IsType<ContentHttpResult>(await Fetch()).ResponseContent;
            var cache = Globals.M3u8Cache[id];
            var age = DateTime.UtcNow.AddSeconds(-3);
            cache.FetchedAt = age;
            handler.Body = Window(100, (10, 3), (13, 3));
            Assert.Equal(first, Assert.IsType<ContentHttpResult>(await Fetch()).ResponseContent);
            Assert.Same(cache, Globals.M3u8Cache[id]);
            Assert.Equal(age, cache.FetchedAt);
            cache.FetchedAt = DateTime.UtcNow.AddSeconds(-7);
            Assert.Equal(502, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Fetch()).StatusCode);
            Assert.True(cache.RejectedWindowReported);
            Assert.Equal(handler.Body, cache.FaultRawContent);
            handler.Body = Window(9001, (34, 3), (37, 3));
            Assert.Contains("#EXT-X-MEDIA-SEQUENCE:9001", Assert.IsType<ContentHttpResult>(await Fetch()).ResponseContent);
            // A new session has no obligation to keep the old public sequence base.
            Globals.M3u8Cache.TryRemove(id, out _);
            handler.Body = Window(100, (10, 3), (13, 3));
            Assert.Contains("#EXT-X-MEDIA-SEQUENCE:100", Assert.IsType<ContentHttpResult>(await Fetch()).ResponseContent);
        }
        finally
        {
            Globals.M3u8Cache.TryRemove(id, out _);
            Globals.Extractors.TryRemove(id, out _);
            if (Globals.HuyaRefreshLocks.TryRemove(id, out var gate)) gate.Dispose();
            File.Delete(Path.Combine(directory, "lifecycle.log"));
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private sealed class Reply : HttpMessageHandler
    {
        public string Body { get; set; } = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body) });
    }
}
