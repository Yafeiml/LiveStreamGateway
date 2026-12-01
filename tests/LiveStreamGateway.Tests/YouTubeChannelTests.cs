using System.Text.Json;

namespace LiveStreamGateway.Tests;

public class YouTubeChannelTests
{
    private const string Live = "https://www.youtube.com/@pgl/live";
    private const string Streams = "https://www.youtube.com/@pgl/streams";
    private const string Watch = "https://www.youtube.com/watch?v=wuavaDRo-8E";
    private const string Event = """
        {"live_status":"is_live","title":"[B] Match","formats":[{"protocol":"m3u8_native",
        "url":"https://rr.googlevideo.com/hls","height":1080,"fps":60,"vcodec":"avc1","acodec":"aac"}]}
        """;
    private static YouTubeExtractor.Metadata Metadata(string json, string diagnostic = "") =>
        new(JsonDocument.Parse(json), diagnostic);

    [Theory]
    [InlineData("http://m.youtube.com/@pgl?from=menu", "@pgl")]
    [InlineData("https://youtube.com/@pgl/live/", "@pgl")]
    [InlineData("https://www.youtube.com/@pgl/streams", "@pgl")]
    [InlineData("https://www.youtube.com/@赛事", "@%E8%B5%9B%E4%BA%8B")]
    [InlineData("https://youtube.com/channel/UC5jpxDZx4yoBo324pMQ91Ww/streams", "channel/UC5jpxDZx4yoBo324pMQ91Ww")]
    [InlineData("https://youtube.com/c/My.Stream/live", "c/My.Stream")]
    [InlineData("https://youtube.com/user/streams", "user/streams")]
    public void NormalizesChannelToLiveEntry(string input, string path)
    {
        Assert.True(YouTubeExtractor.TryNormalizeUrl(input, out var url, out _, out var channel));
        Assert.True(channel);
        Assert.Equal($"https://www.youtube.com/{path}/live", url);
    }

    [Theory]
    [InlineData("https://youtube.com.evil.invalid/@pgl")]
    [InlineData("https://@youtube.com/@pgl")]
    [InlineData("https://u:pw@youtube.com/@pgl")]
    [InlineData("https://youtube.com:88/@pgl")]
    [InlineData("ftp://youtube.com/@pgl")]
    [InlineData("https://youtu.be/@pgl")]
    [InlineData("https://youtube.com/channel/UC123")]
    [InlineData("https://youtube.com/channel/uc5jpxDZx4yoBo324pMQ91Ww")]
    [InlineData("https://youtube.com/@pgl/videos")]
    [InlineData("https://youtube.com/@pgl/../@other/live")]
    [InlineData("https://youtube.com/c/%2e%2e/live")]
    [InlineData("https://youtube.com/@pgl%2flive")]
    [InlineData("https://youtube.com/@pgl%0D")]
    [InlineData("https://youtube.com/@pgl;&whoami")]
    [InlineData("https://youtube.com\\@pgl/live")]
    [InlineData("https://youtube.com/user//streams")]
    public void RejectsInvalidOrAmbiguousChannelPaths(string input) =>
        Assert.False(YouTubeExtractor.TryNormalizeUrl(input, out _, out _, out _));

    [Fact]
    public void SuggestedIdsAreStableAndSeparateIndependentStages()
    {
        string Id(string? filter) => YouTubeExtractor.SuggestedChannelId(Live, "@pgl", true, filter);
        Assert.Equal(Id(" [a] "), Id("[A]"));
        Assert.NotEqual(Id("[A]"), Id("[B]"));
        Assert.NotEqual(Id(null), Id("[A]"));
        Assert.Matches("^[A-Za-z0-9_-]+$", YouTubeExtractor.SuggestedChannelId(Live, "@赛事", true, "../?"));
        Assert.Equal("youtube_wuavaDRo-8E", YouTubeExtractor.SuggestedChannelId(Watch, "wuavaDRo-8E", false, null));
    }

    [Fact]
    public void TitleFilterIsOptionalInExistingConfigsAndTrimmedOnRoundTrip()
    {
        var channel = JsonSerializer.Deserialize<ChannelConfig>("""{"Id":"pgl","Platform":"youtube"}""")!;
        Assert.Null(channel.TitleFilter);
        channel.TitleFilter = "  \t ";
        Assert.False(JsonSerializer.SerializeToElement(channel).TryGetProperty("TitleFilter", out _));
        channel.TitleFilter = " [A]  ";
        var saved = JsonSerializer.SerializeToElement(channel);
        Assert.Equal("[A]", saved.GetProperty("TitleFilter").GetString());
        Assert.Equal("[A]", saved.Deserialize<ChannelConfig>()!.TitleFilter);
    }

    [Fact]
    public void YouTubeSessionFingerprintOnlyChangesForAnEffectiveFilterChange()
    {
        string Fingerprint(string filter) => StreamManagerService.SourceFingerprint(
            new ChannelConfig { Platform = "youtube", Url = Live, TitleFilter = filter });
        Assert.Equal(Fingerprint("[A]"), Fingerprint(" [a] "));
        Assert.NotEqual(Fingerprint("[A]"), Fingerprint("[B]"));
    }

    [Theory]
    [InlineData("YouTube 频道当前未开播。", ChannelState.Offline, "未开播")]
    [InlineData("未找到匹配标题的 YouTube 直播。", ChannelState.Offline, "未开播")]
    [InlineData("YouTube 直播已预约。", ChannelState.Offline, "已预约")]
    [InlineData("YouTube 直播已结束。", ChannelState.Ended, "直播已结束")]
    public void ManagerKeepsChannelDiscoveryActive(string detail, ChannelState expectedState, string expectedMessage)
    {
        var error = "解析失败: Not Live (未开播)：" + detail;
        Assert.True(StreamManagerService.IsOfflineResult(error));
        Assert.Equal((expectedState, expectedMessage), StreamManagerService.ClosedSourceStatus(error));
    }

    [Fact]
    public async Task UnfilteredLiveChannelUsesOnlyTheDirectResult()
    {
        var calls = new List<string>();
        var source = await YouTubeExtractor.ResolveChannelAsync(Live, "auto", " ",
            (url, flat, _) =>
            {
                Assert.False(flat);
                calls.Add(url);
                return Task.FromResult(Metadata(Event));
            }, TestContext.Current.CancellationToken, new(), "");
        Assert.Equal(new[] { Live }, calls);
        Assert.Equal("1080p60", source.Quality);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" [b] ")]
    public async Task FindsLiveEventInListingAndResolvesItsValidatedId(string? filter)
    {
        const string listing = """
            {"entries":[{"id":"ignored!url","title":"[B] Bad","live_status":"is_live"},
             {"id":"abcdefghijk","title":"[B] Tomorrow","live_status":"is_upcoming"},
             {"id":"wuavaDRo-8E","url":"https://elsewhere.invalid","title":"[B] Match","live_status":"is_live"}]}
            """;
        var calls = new List<(string, bool)>();
        var source = await YouTubeExtractor.ResolveChannelAsync(Live, "auto", filter,
            (url, flat, _) =>
            {
                calls.Add((url, flat));
                if (url == Live) throw YouTubeExtractor.ExtractionError("The channel is not currently live");
                return Task.FromResult(Metadata(url == Streams ? listing : Event));
            }, TestContext.Current.CancellationToken, new(), "");
        var expected = new List<(string, bool)> { (Streams, true), (Watch, false) };
        if (filter == null) expected.Insert(0, (Live, false));
        Assert.Equal(expected, calls);
        Assert.Equal("[B] Match", source.Title);
    }

    [Theory]
    [InlineData(null, "was_live", "YouTube 频道当前未开播")]
    [InlineData("[B]", "was_live", "未找到匹配标题")]
    [InlineData("[B]", "is_upcoming", "已预约")]
    [InlineData("[A]", "is_upcoming", "未找到匹配标题")]
    [InlineData("[B]", "is_live", "未找到匹配标题")]
    [InlineData("[B]", "unknown", "无法确认直播状态")]
    public async Task ChannelNeverEndsWhenAnEventFinishes(string? filter, string status, string expected)
    {
        var listing = JsonSerializer.Serialize(new { entries = new[] { new { id = "wuavaDRo-8E", title = "[B] Match", live_status = status } } });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => YouTubeExtractor.ResolveChannelAsync(
            Live, "auto", filter, (url, _, _) => Task.FromResult(Metadata(
                url == Streams ? listing : """{"live_status":"post_live"}""")), TestContext.Current.CancellationToken, new(), ""));
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("直播已结束", error.Message);
        if (status == "unknown") Assert.DoesNotContain("Not Live", error.Message);
        else Assert.StartsWith("Not Live", error.Message);
    }

    [Fact]
    public async Task ListingTransportFailureIsNotReportedAsOffline()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => YouTubeExtractor.ResolveChannelAsync(
            Live, "auto", "[A]", (_, _, _) => throw YouTubeExtractor.ExtractionError("network failure"), TestContext.Current.CancellationToken, new(), ""));
        Assert.DoesNotContain("Not Live", error.Message);
    }

    private const string Stages = """
        {"entries":[{"id":"aaaaaaaaaaa","title":"[A] Match","live_status":"is_live"},
                    {"id":"wuavaDRo-8E","title":"[B] Match","live_status":"is_live"}]}
        """;

    [Theory]
    [InlineData("""{"live_status":null,"formats":[]}""", "Sign in to confirm you're not a bot")]
    [InlineData("""{"live_status":"is_live","formats":[]}""", "Sign in to confirm you’re not a bot")]
    [InlineData("""{"live_status":"is_live","title":"[A] Match","formats":[]}""", "not a bot")]
    public async Task RecognizesChallengeInSuccessfulButIncompleteWatchMetadata(string detail, string diagnostic)
    {
        var calls = new List<string>();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => YouTubeExtractor.ResolveChannelAsync(
            Live, "auto", "[A]", (url, flat, _) =>
            {
                calls.Add(url);
                return Task.FromResult(YouTubeExtractor.ParseMetadataResult(0,
                    flat ? Stages : detail, flat ? "" : diagnostic + " token=private-fixture"));
            }, TestContext.Current.CancellationToken, new(), "viewer"));
        Assert.Equal(new[] { Streams, "https://www.youtube.com/watch?v=aaaaaaaaaaa" }, calls);
        Assert.Equal(YouTubeExtractor.BotCheck, ex.Message);
        Assert.DoesNotContain("private-fixture", ex.Message);
    }

    [Theory]
    [InlineData("was_live", "已结束")]
    [InlineData("post_live", "已结束")]
    [InlineData("is_upcoming", "已预约")]
    [InlineData("not_live", "普通视频")]
    public void ExplicitVideoStatePrecedesAClientChallengeWarning(string status, string expected)
    {
        var metadata = JsonSerializer.SerializeToElement(new { live_status = status });
        var ex = Assert.Throws<InvalidOperationException>(() => YouTubeExtractor.ChooseSource(metadata, "auto", "not a bot"));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task ConcurrentStagesShareOnlyTheirListingAndKeepIndependentCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var firstCaller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new YouTubeExtractor.StreamListings();
        int reads = 0, details = 0;
        async Task<YouTubeExtractor.Metadata> Read(string url, bool flat, CancellationToken token)
        {
            if (flat)
            {
                Interlocked.Increment(ref reads);
                await release.Task.WaitAsync(token);
                return Metadata(Stages);
            }
            Interlocked.Increment(ref details);
            return Metadata(url == Watch ? Event : Event.Replace("[B]", "[A]"));
        }
        Task<YouTubeLiveSource> Stage(string filter, string viewer, CancellationToken token) =>
            YouTubeExtractor.ResolveChannelAsync(Live, "auto", filter, Read, token, cache, viewer);
        var first = Stage("[A]", "viewer", firstCaller.Token);
        var second = Stage("[B]", "viewer", ct);
        firstCaller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();
        Assert.Equal("[B] Match", (await second).Title);
        Assert.Equal("[A] Match", (await Stage("[A]", "viewer", ct)).Title);
        Assert.Equal(1, reads);
        Assert.Equal(2, details);
        await Stage("[A]", "another-viewer", ct);
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData("""{"live_status":"post_live"}""")]
    [InlineData("""{"live_status":"was_live"}""")]
    [InlineData("""{"live_status":"is_live","title":"Another stage"}""")]
    public async Task StaleDetailInvalidatesTheSharedChannelListing(string stale)
    {
        var cache = new YouTubeExtractor.StreamListings();
        int lists = 0, details = 0;
        Task<YouTubeExtractor.Metadata> Read(string url, bool flat, CancellationToken token)
        {
            if (!flat) return Task.FromResult(Metadata(++details == 1 ? stale : Event));
            ++lists;
            return Task.FromResult(Metadata(Stages));
        }
        Task<YouTubeLiveSource> Resolve() => YouTubeExtractor.ResolveChannelAsync(Live, "auto", "[B]", Read,
            TestContext.Current.CancellationToken, cache, "viewer");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(Resolve);
        Assert.Contains("未开播", ex.Message);
        Assert.Equal("[B] Match", (await Resolve()).Title);
        Assert.Equal(2, lists);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task ListingsExpireAfterNinetySecondsAndFailuresAreNotCached()
    {
        var clock = new Clock();
        var cache = new YouTubeExtractor.StreamListings(clock);
        int lists = 0;
        Task<YouTubeExtractor.Metadata> Read(string url, bool flat, CancellationToken token)
        {
            if (!flat) return Task.FromResult(Metadata(Event));
            if (++lists == 1) return Task.FromResult(Metadata("{}", "not a bot"));
            return Task.FromResult(Metadata(Stages));
        }
        Task<YouTubeLiveSource> Resolve() => YouTubeExtractor.ResolveChannelAsync(Live, "auto", "[B]", Read,
            TestContext.Current.CancellationToken, cache, "viewer");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(Resolve);
        Assert.Equal(YouTubeExtractor.BotCheck, ex.Message);
        await Resolve();
        clock.Now = clock.Now.AddSeconds(89);
        await Resolve();
        Assert.Equal(2, lists);
        clock.Now = clock.Now.AddSeconds(1);
        await Resolve();
        Assert.Equal(3, lists);
    }
}
