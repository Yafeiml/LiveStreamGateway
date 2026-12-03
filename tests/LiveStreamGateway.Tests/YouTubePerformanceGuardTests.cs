using System.Text.Json;
using Xunit;

namespace LiveStreamGateway.Tests;

public sealed class YouTubePerformanceGuardTests
{
    private static readonly DateTime Epoch = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Token = CancellationToken.None;

    [Theory]
    [InlineData(7.1, true)]
    [InlineData(8.5, false)]
    [InlineData(10.1, false)]
    public void UsesActualMediaDurationAfterThirtySecondWarmupAndFullSixtySecondWindow(double mediaPerTenSeconds, bool slow)
    {
        var guard = new YouTubePerformanceGuard();
        for (int i = 0; i <= 9; i++)
        {
            var segments = new[] { ((long)i, mediaPerTenSeconds) };
            bool observed = guard.Observe(Epoch.AddSeconds(i * 10), segments);
            Assert.Equal(i == 9 && slow, observed);
            Assert.False(guard.Observe(Epoch.AddSeconds(i * 10), segments)); // same poll cannot double count
        }
    }

    [Fact]
    public void MissingOverlapAndMissedPollsCannotBeCountedAsSlowMedia()
    {
        var guard = new YouTubePerformanceGuard();
        for (int i = 0; i <= 8; i++) Assert.False(guard.Observe(Epoch.AddSeconds(i * 10), [(i, 6)]));
        Assert.False(guard.Observe(Epoch.AddSeconds(90), [(100, 3)]));
        Assert.False(guard.Observe(Epoch.AddSeconds(190), [(101, 3)]));
    }

    private static YouTubeLiveSource Renditions(params (int Height, int Fps, string Codec)[] rungs)
    {
        var formats = rungs.Select((r, i) => new
        {
            url = $"https://cdn.googlevideo.com/f{i}/index.m3u8", protocol = "m3u8_native",
            height = r.Height, width = r.Height * 16 / 9, fps = r.Fps, vcodec = r.Codec, acodec = "aac"
        });
        return YouTubeExtractor.ChooseSource(JsonSerializer.SerializeToElement(new { live_status = "is_live", formats }), "auto")
            with { ResolvedAtUtc = Epoch };
    }

    private sealed class Resolver(YouTubeLiveSource source)
    {
        internal int Calls;
        internal Task<YouTubeLiveSource> Resolve() { Calls++; return Task.FromResult(source); }
        internal static Task<YouTubeLiveSource> Prepare(YouTubeLiveSource selected, bool reused) => Task.FromResult(selected);
    }

    [Fact]
    public async Task SlowTranscodePrefersHighestCopySourceAndRebuildsWithZeroAdditionalLookups()
    {
        var resolver = new Resolver(Renditions((2160,60,"vp9"), (1440,60,"vp9"), (1080,60,"avc1"), (720,60,"avc1")));
        var cache = new YouTubeSourceCache("fingerprint");
        var full = await cache.OpenAsync(Epoch, resolver.Resolve, Resolver.Prepare, Token);
        Assert.False(full.Reused);
        Assert.Equal("2160p60", full.Quality);
        var reopened = await cache.OpenAsync(Epoch.AddMinutes(2), resolver.Resolve, Resolver.Prepare, Token);
        Assert.True(reopened.Reused);
        var change = cache.RecordRecovery(Epoch.AddMinutes(3), "low-throughput");
        Assert.Equal(("2160p60", "1080p60", "low-throughput"), change);
        var hd = await cache.OpenAsync(Epoch.AddMinutes(3), resolver.Resolve, Resolver.Prepare, Token);
        Assert.True(hd.Reused);
        Assert.True(YouTubeFfmpeg.CanCopyVideo(hd.Video.Codec));
        Assert.Contains("1080p60", cache.FallbackMessage);
        Assert.Null(cache.RecordRecovery(Epoch.AddMinutes(4), "low-throughput"));
        Assert.Null(cache.RecordRecovery(Epoch.AddMinutes(5), "segment-skip"));
        Assert.Equal(1, resolver.Calls);

        cache.Clear();
        Assert.Null(cache.FallbackMessage);
        Assert.Equal("2160p60", (await cache.OpenAsync(Epoch.AddMinutes(6), resolver.Resolve, Resolver.Prepare, Token)).Quality);
        Assert.Equal(2, resolver.Calls);
    }

    [Fact]
    public async Task OnlyTwoConsecutiveCommittedRecoveriesOnTheSameRenditionInsideTenMinutesCount()
    {
        var resolver = new Resolver(Renditions((2160,60,"vp9"), (2160,30,"av01"), (1440,60,"vp9"), (720,60,"vp9")));
        var cache = new YouTubeSourceCache("fingerprint");
        await cache.OpenAsync(Epoch, resolver.Resolve, Resolver.Prepare, Token);
        Assert.Null(cache.RecordRecovery(Epoch, "segment-skip"));
        Assert.Null(cache.RecordRecovery(Epoch.AddMinutes(1), "manifest-stale"));
        Assert.Null(cache.RecordRecovery(Epoch.AddMinutes(2), "large-timestamp-discontinuity"));
        Assert.Null(cache.RecordRecovery(Epoch.AddMinutes(13), "segment-skip"));
        Assert.Equal(("2160p60", "1440p60", "large-timestamp-discontinuity"),
            cache.RecordRecovery(Epoch.AddMinutes(17), "large-timestamp-discontinuity"));
        var hd = await cache.OpenAsync(Epoch.AddMinutes(17), resolver.Resolve, Resolver.Prepare, Token);
        Assert.Equal("1440p60", hd.Quality);
        Assert.Null(cache.RecordRecovery(Epoch.AddMinutes(18), "segment-skip"));
        Assert.Equal(1, resolver.Calls);
    }

    [Theory]
    [InlineData(30, "2160p", "4K")]
    [InlineData(50, "2160p50", "4K50")]
    public async Task FallbackReasonDisplays4KAndPreservesTheRawRendition(int fps, string raw, string label)
    {
        var resolver = new Resolver(Renditions((2160, 60, "vp9"), (2160, fps, "avc1")));
        var cache = new YouTubeSourceCache("fingerprint");
        await cache.OpenAsync(Epoch, resolver.Resolve, Resolver.Prepare, Token);
        Assert.Equal(("2160p60", raw, "low-throughput"), cache.RecordRecovery(Epoch.AddMinutes(1), "low-throughput"));
        Assert.Equal($"出片速度低于实时，已切换至 {label}", cache.FallbackMessage);
        var next = await cache.OpenAsync(Epoch.AddMinutes(1), resolver.Resolve, Resolver.Prepare, Token);
        Assert.Equal(raw, next.Quality);
    }

    [Fact]
    public async Task FailedPreparationInvalidatesAllSameResolutionCandidatesAndResolvesExactlyOnce()
    {
        var resolver = new Resolver(Renditions((2160,60,"vp9"), (1080,60,"avc1")));
        var cache = new YouTubeSourceCache("fingerprint");
        await cache.OpenAsync(Epoch, resolver.Resolve, Resolver.Prepare, Token);
        cache.RecordRecovery(Epoch, "low-throughput");
        var reusedFlags = new List<bool>();
        var restored = await cache.OpenAsync(Epoch.AddMinutes(1), resolver.Resolve, (source, reused) =>
        {
            reusedFlags.Add(reused);
            return reused ? throw new HttpRequestException() : Task.FromResult(source);
        }, Token);
        Assert.Equal([true, false], reusedFlags);
        Assert.Equal(2, resolver.Calls);
        Assert.Null(cache.FallbackMessage);
        Assert.Equal("2160p60", restored.Quality);
    }

    [Theory]
    [InlineData("https://cdn.googlevideo.com/test", 240)]
    [InlineData("https://cdn.googlevideo.com/media?expire=1893456060", 1)]
    [InlineData("https://cdn.googlevideo.com/expire/1893456060/test", 1)]
    public async Task CacheHonorsFourHoursAndEarlierSignedExpiry(string url, int minutes)
    {
        var root = Renditions((2160,60,"vp9"));
        var resolver = new Resolver(root with { Video = root.Video with { Url = url } });
        var cache = new YouTubeSourceCache("fingerprint");
        await cache.OpenAsync(Epoch, resolver.Resolve, Resolver.Prepare, Token);
        Assert.True(cache.IsFresh(Epoch.AddMinutes(minutes).AddTicks(-1)));
        Assert.False(cache.IsFresh(Epoch.AddMinutes(minutes)));
        await cache.OpenAsync(Epoch.AddMinutes(minutes), resolver.Resolve, Resolver.Prepare, Token);
        Assert.Equal(2, resolver.Calls);
    }

    [Theory]
    [InlineData("event-A", "1080p60")]
    [InlineData("event-B", "2160p60")]
    public async Task ExpiredSessionDropsUrlsAndOnlyCarriesSlowRungToTheSameBroadcast(string newId, string expected)
    {
        var cache = new YouTubeSourceCache("fingerprint");
        var source = Renditions((2160,60,"vp9"), (1080,60,"avc1")) with { BroadcastId = "event-A" };
        var renewedAt = Epoch.AddHours(4);
        int calls = 0;
        Task<YouTubeLiveSource> Resolve() => Task.FromResult(++calls == 1 ? source
            : source with { BroadcastId = newId, ResolvedAtUtc = renewedAt });
        await cache.OpenAsync(Epoch, Resolve, Resolver.Prepare, Token);
        cache.ReleaseExpired(renewedAt);
        Assert.False(cache.IsFresh(renewedAt));
        Assert.True(cache.HasCheaperRendition(renewedAt));
        Assert.Null(cache.RecordRecovery(renewedAt, "low-throughput"));
        var renewed = await cache.OpenAsync(renewedAt, Resolve, Resolver.Prepare, Token);
        Assert.Equal(expected, renewed.Quality);
        Assert.Equal(newId == "event-A", cache.TakeChange() != null);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(410, true)]
    [InlineData(404, false)]
    [InlineData(503, false)]
    public void NativeManifestDenialUsesOnlyExplicitHttpStatus(int status, bool expired)
    {
        var safe = YouTubeFfmpeg.SafeDiagnostic($"[https] HTTP error {status} while reading");
        Assert.Equal(expired, YouTubeFfmpeg.IsAccessDeniedDiagnostic(safe!));
    }
}
