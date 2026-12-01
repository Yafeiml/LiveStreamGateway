using System.Text.Json;
using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

public class YouTubeExtractorTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=wuavaDRo-8E&t=30")]
    [InlineData("https://youtu.be/wuavaDRo-8E?si=example")]
    [InlineData("https://youtube.com/live/wuavaDRo-8E")]
    [InlineData("https://m.youtube.com/embed/wuavaDRo-8E")]
    public void RecognizesOnlyTheSelectedVideo(string url)
    {
        Assert.True(YouTubeExtractor.TryGetVideoId(url, out var id));
        Assert.Equal("wuavaDRo-8E", id);
    }

    [Theory]
    [InlineData("https://www.youtube.com/@pgl")]
    [InlineData("https://youtube.com.invalid/watch?v=wuavaDRo-8E")]
    [InlineData("https://www.youtube.com/watch?v=wuavaDRo-8E&v=aaaaaaaaaaa")]
    [InlineData("https://youtube.com:8811/watch?v=wuavaDRo-8E")]
    public void RejectsAmbiguousOrForeignUrls(string url) =>
        Assert.False(YouTubeExtractor.TryGetVideoId(url, out _));

    private const string Row = ".youtube.com\tTRUE\t/\tTRUE\t0\tfixture\tlocal-test";

    [Fact]
    public void ImportsOnlyYouTubeRowsAndPreservesHttpOnly()
    {
        Assert.True(YouTubeExtractor.TryNormalizeCookies("# export\r\n#HttpOnly_" + Row + "\r\n", out var jar, out _));
        Assert.Equal("# Netscape HTTP Cookie File\n#HttpOnly_" + Row + "\n", jar);
        Assert.False(YouTubeExtractor.TryNormalizeCookies(Row + "\n" + Row.Replace("youtube.com", "google.com"), out jar, out _));
        Assert.Empty(jar);
        Assert.True(YouTubeExtractor.TryNormalizeCookies(Row.Replace("/\tTRUE", "/\tFALSE"), out jar, out _));
        Assert.Contains(Row, jar);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Cookie: ")]
    [InlineData("cookie:")]
    public void AcceptsSingleRequestValueWithoutChangingItsContents(string prefix)
    {
        string input = prefix + "__Host-fixture=YQ==; prefs=tz%3DUTC; empty=; __Host-fixture=later; PREFS=other;";
        Assert.True(YouTubeExtractor.TryNormalizeCookies(input, out var jar, out var error));
        Assert.Empty(error);
        const string host = ".youtube.com\tTRUE\t/\tTRUE\t0\t";
        Assert.Equal("# Netscape HTTP Cookie File\n" + host + "__Host-fixture\tYQ==\n"
            + host + "prefs\ttz%3DUTC\n" + host + "empty\t\n" + host + "PREFS\tother\n", jar);
        Assert.True(YouTubeExtractor.TryNormalizeCookies(jar, out var saved, out _));
        Assert.Equal(jar, saved);
    }

    [Theory]
    [InlineData("Cookie: ")]
    [InlineData("invalid name=local-test")]
    [InlineData("=local-test")]
    [InlineData("Cookie: fixture=local-test\r\nAuthorization: example")]
    [InlineData("Cookie: fixture=local-test\nCookie: second=example")]
    [InlineData("fixture=local-test\tvalue")]
    [InlineData("fixture=local-test\0value")]
    [InlineData("fixture=local-test; broken")]
    [InlineData("Set-Cookie: fixture=local-test; Secure")]
    public void RejectsMalformedRequestDataWithoutEchoingOrImportingIt(string input)
    {
        Assert.False(YouTubeExtractor.TryNormalizeCookies(input, out var jar, out var error));
        Assert.Empty(jar);
        Assert.DoesNotContain("local-test", error);
    }

    [Fact]
    public void RejectsInputThatExceedsTheLimitAfterExpandingTheCookieJar()
    {
        string input = string.Join(';', Enumerable.Range(0, 9000).Select(i => $"x{i}=v"));
        Assert.InRange(input.Length, 1, YouTubeExtractor.MaxCookieBytes);
        Assert.False(YouTubeExtractor.TryNormalizeCookies(input, out var jar, out _));
        Assert.Empty(jar);
    }

    [Theory]
    [InlineData("was_live", "已结束")]
    [InlineData("post_live", "已结束")]
    [InlineData("is_upcoming", "已预约")]
    [InlineData("not_live", "普通视频")]
    [InlineData("", "无法确认")]
    public void KeepsLifecycleStatesDistinct(string state, string expected)
    {
        var json = JsonSerializer.SerializeToElement(new { live_status = state });
        var ex = Assert.Throws<InvalidOperationException>(() => YouTubeExtractor.ChooseSource(json, "auto"));
        Assert.Contains(expected, ex.Message);
    }

    private static readonly JsonElement Live = JsonDocument.Parse("""
    {
      "live_status":"is_live", "title":"fixture", "http_headers":{"User-Agent":"viewer"},
      "formats":[
        {"protocol":"m3u8_native","url":"https://rr.googlevideo.com/4k","height":2160,"width":3840,"fps":59.94,"vcodec":"vp09","acodec":"none"},
        {"protocol":"m3u8_native","url":"https://rr.googlevideo.com/4k-sdr","height":2160,"fps":30,"vcodec":"avc1","acodec":"none"},
        {"protocol":"m3u8_native","url":"https://rr.googlevideo.com/1080","height":1080,"fps":60,"vcodec":"avc1","acodec":"mp4a.40.2"},
        {"protocol":"m3u8_native","url":"https://rr.googlevideo.com/480","height":480,"fps":30,"vcodec":"avc1","acodec":"mp4a.40.2"},
        {"protocol":"m3u8_native","url":"https://rr.googlevideo.com/opus","vcodec":"none","acodec":"opus","tbr":160},
        {"protocol":"m3u8_native","url":"https://rr.googlevideo.com/aac","vcodec":"none","acodec":"mp4a.40.2","tbr":128},
        {"protocol":"m3u8_native","url":"https://rr.googlevideo.com/drm","height":4320,"fps":60,"vcodec":"av01","acodec":"aac","has_drm":true}
      ]
    }
    """).RootElement;

    [Fact]
    public void PrefersActual4K60AndPairsItWithAudio()
    {
        var source = YouTubeExtractor.ChooseSource(Live, "auto");
        Assert.Equal("2160p60", source.Quality);
        Assert.Equal("vp09", source.Video.Codec);
        Assert.Equal(3840, source.Video.Width);
        Assert.Equal("viewer", source.Video.UserAgent);
        Assert.Equal("https://rr.googlevideo.com/aac", source.Audio?.Url);
        Assert.Equal(new[] { "2160p60", "2160p", "1080p60", "480p" }, source.AvailableQualities);
    }

    [Theory]
    [InlineData("2160p", "2160p")]
    [InlineData("2160p60", "2160p60")]
    [InlineData("1440p60", "1080p60")]
    [InlineData("1080p60", "1080p60")]
    [InlineData("1080p", "480p")]
    [InlineData("720p60", "480p")]
    [InlineData("720p", "480p")]
    [InlineData("480p", "480p")]
    public void AppliesBothHeightAndFpsCeilings(string requested, string expected)
    {
        var source = YouTubeExtractor.ChooseSource(Live, requested);
        Assert.Equal(expected, source.Quality);
        if (source.Video.AudioCodec != null) Assert.Null(source.Audio);
    }

    [Fact]
    public void DoesNotInventFormatsOrExposeDiagnostics()
    {
        var unreadable = JsonDocument.Parse("""
        {"live_status":"is_live","formats":[
          {"url":"https://elsewhere.invalid/live","protocol":"m3u8_native","height":2160,"vcodec":"avc1","acodec":"aac"},
          {"url":"https://rr.googlevideo.com/seg","protocol":"http_dash_segments","height":2160,"vcodec":"vp09","acodec":"none"}
        ]}
        """).RootElement;
        Assert.Throws<InvalidOperationException>(() => YouTubeExtractor.ChooseSource(unreadable, "OD"));
        Assert.DoesNotContain("secret", YouTubeExtractor.ExtractionError("403 https://host/?token=secret").Message);
        Assert.DoesNotContain("Not Live", YouTubeExtractor.ExtractionError("403 Forbidden").Message);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("OD")]
    [InlineData(null)]
    public void DefaultPrefers4K60AndReevaluatesDisappearingRenditions(string? quality)
    {
        var available = new List<(int height, int fps)> { (4320, 60), (2160, 120), (2160, 60), (2160, 30), (1440, 60) };
        YouTubeLiveSource Resolve() => YouTubeExtractor.ChooseSource(JsonSerializer.SerializeToElement(new
        {
            live_status = "is_live",
            formats = available.Select(f => new { f.height, f.fps, protocol = "m3u8_native", url = "https://rr.googlevideo.com/mux",
                vcodec = "avc1", acodec = "mp4a.40.2" })
        }), quality);
        Assert.Equal("2160p60", Resolve().Quality);
        available.Remove((2160, 60));
        Assert.Equal("2160p", Resolve().Quality);
        available.Remove((2160, 30));
        Assert.Equal("1440p60", Resolve().Quality);
        available.Remove((1440, 60));
        Assert.Equal("2160p120", Resolve().Quality);
    }

    [Fact]
    public void UsesTheDashManifestWithExplicitAudioAndVideoRepresentations()
    {
        var formats = JsonDocument.Parse("""
        {"live_status":"is_live","formats":[
          {"format_id":"337-dash","url":"https://rr.googlevideo.com/not-a-playable-segment-base","manifest_url":"https://manifest.googlevideo.com/live.mpd","protocol":"http_dash_segments","height":2160,"fps":60,"vcodec":"vp09","acodec":"none"},
          {"format_id":"140","url":"https://rr.googlevideo.com/audio-base","manifest_url":"https://manifest.googlevideo.com/live.mpd","protocol":"http_dash_segments","vcodec":"none","acodec":"mp4a.40.2"},
          {"format_id":"312","url":"https://rr.googlevideo.com/playlist","protocol":"m3u8_native","height":1080,"fps":60,"vcodec":"avc1","acodec":"none"}
        ]}
        """).RootElement;
        var source = YouTubeExtractor.ChooseSource(formats, "2160p60");
        Assert.Equal("2160p60", source.Quality);
        Assert.Equal("337", source.Video.RepresentationId);
        Assert.Equal("140", source.Audio?.RepresentationId);
        Assert.Equal("https://manifest.googlevideo.com/live.mpd", source.Video.Url);
        Assert.Equal(source.Video.Url, source.Audio?.Url);
    }

    private const string LiveVideoUrl = "https://rr.googlevideo.com/videoplayback?id=live.1&itag=315&live=1&source=yt_live_broadcast&mime=video%2Fwebm&sig=fixture";
    private const string LiveAudioUrl = "https://rr.googlevideo.com/videoplayback?id=live.1&itag=140&live=1&source=yt_live_broadcast&mime=audio%2Fmp4&sig=fixture";
    private static object Video(string url, int height = 2160, string protocol = "https", double fps = 60, string codec = "vp9") =>
        new { protocol, url, height, fps, vcodec = codec, acodec = protocol == "https" ? "none" : "mp4a.40.2" };
    private static object Audio(string url, string codec = "mp4a.40.2", string protocol = "https", int bitrate = 128) =>
        new { protocol, url, vcodec = "none", acodec = codec, tbr = bitrate };
    private static YouTubeLiveSource Pick(string quality, params object[] formats) =>
        YouTubeExtractor.ChooseSource(JsonSerializer.SerializeToElement(new { live_status = "is_live", formats }), quality);

    [Theory]
    [InlineData("1080p", 1080)]
    [InlineData("480p", 720)]
    public void RelaxesFpsAtTheBestAllowedHeightOrTheLowestAvailableHeight(string preset, int expectedHeight)
    {
        var formats = new List<object> { Audio(LiveAudioUrl), Video(LiveVideoUrl, expectedHeight, fps: 59.94, codec: "avc1") };
        foreach (var height in new[] { 720, 1080, 1440 })
        {
            string url = $"https://rr.googlevideo.com/{height}";
            formats.Add(Video(url + "/60.m3u8", height, "m3u8", 60, "avc1"));
            formats.Add(Video(url + "/5994.m3u8", height, "m3u8", 59.94));
            formats.Add(Video(url + "/avc.m3u8", height, "m3u8", 59.94, "avc1"));
        }
        var source = Pick(preset, formats.ToArray());
        Assert.Equal($"https://rr.googlevideo.com/{expectedHeight}/avc.m3u8", source.Video.Url);
        Assert.Equal(59.94, source.Video.Fps);
    }

    [Theory]
    [InlineData(480, 30, 720, 60, 480)]
    [InlineData(480, 50, 720, 60, 720)]
    [InlineData(2160, 30, 1080, 60, 1080)]
    public void SelectsManifestFallbackIndependentlyOfTheFragmentRendition(
        int firstHeight, int firstFps, int secondHeight, int secondFps, int expectedHeight)
    {
        var source = Pick("720p", Video(LiveVideoUrl, 720, fps: 30), Audio(LiveAudioUrl),
            Video("https://rr.googlevideo.com/first.m3u8", firstHeight, "m3u8", firstFps),
            Video("https://rr.googlevideo.com/second.m3u8", secondHeight, "m3u8", secondFps));
        Assert.True(source.Video.LiveFragments);
        Assert.Equal(expectedHeight, source.Fallback?.Video.Height);
        Assert.False(source.Fallback!.Video.LiveFragments);
    }

    [Fact]
    public void PairsNumberedFragmentsByBroadcastAndKeepsPlayableHlsFallback()
    {
        const string hls = "https://rr.googlevideo.com/1080.m3u8";
        var source = Pick("auto", Video(LiveVideoUrl), Video(hls, 1080, "m3u8_native"),
            Audio(LiveAudioUrl.Replace("live.1", "other"), bitrate: 250),
            Audio(LiveAudioUrl.Replace("itag=140", "itag=251").Replace("audio%2Fmp4", "audio%2Fwebm"), "opus", bitrate: 200),
            Audio(LiveAudioUrl), Audio("https://rr.googlevideo.com/audio.m3u8", protocol: "m3u8", bitrate: 300));
        Assert.Equal("2160p60", source.Quality);
        Assert.True(source.Video.LiveFragments);
        Assert.Null(source.Video.RepresentationId);
        Assert.True(source.Audio!.LiveFragments);
        Assert.Equal(LiveAudioUrl, source.Audio.Url);
        Assert.Equal(new[] { "2160p60", "1080p60" }, source.AvailableQualities);
        Assert.Equal(hls, source.Fallback!.Video.Url);
        Assert.False(source.Fallback.Video.LiveFragments);
        Assert.Null(source.Fallback.Audio);
        Assert.Null(source.Fallback.Fallback);
    }

    [Fact]
    public void KeepsManifestWhenBothTransportsHaveTheSameQuality()
    {
        const string hls = "https://rr.googlevideo.com/1080.m3u8";
        var source = Pick("1080p60", Video(LiveVideoUrl), Video(LiveVideoUrl.Replace("315", "303"), 1080),
            Audio(LiveAudioUrl), Video(hls, 1080, "m3u8"));
        Assert.Equal(hls, source.Video.Url);
        Assert.Null(source.Fallback);
    }

    [Fact]
    public void DoesNotPairSeparateBroadcastsOrMixManifestAndFragmentAudio()
    {
        var incomplete = Pick("auto", Video(LiveVideoUrl), Audio(LiveAudioUrl.Replace("live.1", "other")),
            Audio("https://rr.googlevideo.com/audio.m3u8", protocol: "m3u8"), Video("https://rr.googlevideo.com/1080.m3u8", 1080, "m3u8"));
        Assert.Equal(new[] { "1080p60" }, incomplete.AvailableQualities);
        Assert.Null(incomplete.Fallback);
        var manifestVideo = new { protocol = "m3u8", url = "https://rr.googlevideo.com/only-video.m3u8", height = 2160,
            fps = 60, vcodec = "hevc", acodec = "none" };
        Assert.Throws<InvalidOperationException>(() => Pick("auto", manifestVideo, Audio(LiveAudioUrl)));
    }

    [Theory]
    [InlineData("rr.googlevideo.com", "youtube.com")]
    [InlineData("rr.googlevideo.com", "rr.googlevideo.com.invalid")]
    [InlineData("rr.googlevideo.com", "user@rr.googlevideo.com")]
    [InlineData("rr.googlevideo.com", "rr.googlevideo.com:8899")]
    [InlineData("https://", "http://")]
    [InlineData("/videoplayback", "/other")]
    [InlineData("live=1", "live=0")]
    [InlineData("source=yt_live_broadcast", "source=youtube")]
    [InlineData("sig=fixture", "other=fixture")]
    [InlineData("sig=fixture", "sig=fixture&sq=3")]
    [InlineData("itag=315", "itag=wrong")]
    [InlineData("id=live.1", "id=live.1&id=other")]
    [InlineData("mime=video", "mime=audio")]
    public void FiltersOrdinaryOrMalformedHttpsBeforeMatchingAudio(string original, string replacement)
    {
        var result = Pick("auto", Video(LiveVideoUrl.Replace(original, replacement)), Audio(LiveAudioUrl),
            Video("https://rr.googlevideo.com/1080.m3u8", 1080, "m3u8_native"));
        Assert.Equal(new[] { "1080p60" }, result.AvailableQualities);
    }
}
