using System.Text.Json;
using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

public class YouTubeFfmpegTests
{
    private static YouTubeTrack Video(string codec = "avc1") =>
        new("https://video.example/sample", "Video UA", null, codec, 3840, 2160, 60, null);
    private static YouTubeTrack Audio(string codec = "mp4a.40.2") =>
        new("https://audio.example/sample", "Audio UA", null, codec, 0, 0, 0, null);
    private static string[] Args(YouTubeTrack v, YouTubeTrack? a) =>
        YouTubeFfmpeg.BuildMediaArguments(new(v, a, ["2160p60"], "2160p60", null));

    [Fact]
    public void SplitHlsRetainsBothHeadersAndMapsAudioFromSecondInput()
    {
        var args = Args(Video(), Audio());
        Assert.Equal(2, args.Count(a => a == "-i"));
        Assert.Contains("0:v:0", args);
        Assert.Contains("1:a:0", args);
        Assert.True(Array.IndexOf(args, "Video UA") < Array.IndexOf(args, Video().Url));
        Assert.True(Array.IndexOf(args, "Audio UA") > Array.IndexOf(args, Video().Url));
        Assert.Equal(2, args.Count(a => a == "copy"));
    }

    [Fact]
    public void CombinedInputCopiesCompatibleCodecs()
    {
        var args = Args(Video("hev1.1") with { AudioCodec = "aac" }, null);
        Assert.Equal(1, args.Count(a => a == "-i"));
        Assert.Contains("0:a:0", args);
        Assert.Equal(2, args.Count(a => a == "copy"));
    }

    [Fact]
    public void Incompatible4kTracksAreEncodedWithoutChangingSizeOrFps()
    {
        var args = Args(Video("vp09"), Audio("opus"));
        Assert.Contains("libx264", args);
        Assert.Contains("aac", args);
        Assert.DoesNotContain("-vf", args);
        Assert.DoesNotContain("-r", args);
    }

    [Theory]
    [InlineData(60.0, "60")]
    [InlineData(59.94, "60000/1001")]
    public void LocalYoutubeFragmentInputsStartAtFirstPublishedSegmentWithSourceFrameRate(double fps, string rate)
    {
        var video = Video("vp09") with { Url = "http://127.0.0.1:9898/fragments/video.m3u8", Fps = fps, LiveFragments = true };
        var audio = Audio() with { Url = "http://127.0.0.1:9898/fragments/audio.m3u8", LiveFragments = true };
        var args = Args(video, audio);
        Assert.Equal(2, args.Count(arg => arg == "-live_start_index"));
        Assert.Equal("0", args[Array.IndexOf(args, "-live_start_index") + 1]);
        Assert.Equal(rate, args[Array.IndexOf(args, "-r") + 1]);
        Assert.DoesNotContain("-reconnect_streamed", args);
        Assert.DoesNotContain("-extension_picky", args);
        Assert.DoesNotContain("-allowed_extensions", args);
    }

    [Fact]
    public void ExternalMediaNeverGetsLocalFragmentDemuxerFlags()
    {
        var args = Args(Video("vp09") with { LiveFragments = true }, Audio());
        Assert.DoesNotContain("-allowed_segment_extensions", args);
        Assert.DoesNotContain("-allowed_extensions", args);
        Assert.DoesNotContain("-live_start_index", args);
        Assert.DoesNotContain(args, arg => arg.StartsWith("-reconnect", StringComparison.Ordinal));
        Assert.Equal(2, args.Count(arg => arg == "-rw_timeout"));
        Assert.Equal(2, args.Count(arg => arg == "15000000"));
        Assert.DoesNotContain("-r", args);
    }

    [Theory]
    [InlineData("h264_amf")]
    [InlineData("h264_nvenc")]
    [InlineData("h264_qsv")]
    [InlineData("h264_videotoolbox")]
    public void HardwareEncoderKeepsHlsKeyframesAndDoesNotScale(string encoder)
    {
        var args = YouTubeFfmpeg.HardwareEncodingArguments(encoder, 2160, 60);
        Assert.Equal(encoder, args[Array.IndexOf(args, "-c:v") + 1]);
        Assert.Equal("52", args[Array.IndexOf(args, "-level:v") + 1]);
        Assert.Equal("180", args[Array.IndexOf(args, "-g") + 1]);
        Assert.Equal("expr:gte(t,n_forced*3)", args[Array.IndexOf(args, "-force_key_frames") + 1]);
        Assert.DoesNotContain("-vf", args);
    }

    [Theory]
    [InlineData("vp09", 1920, 1080, 59.94, true)]
    [InlineData("av01", 1, 360, 1, true)]
    [InlineData("vp09", 4096, 2160, 120, true)]
    [InlineData("avc1", 1920, 1080, 60, false)]
    [InlineData("vp09", 0, 720, 60, false)]
    [InlineData("vp09", 4097, 720, 60, false)]
    [InlineData("vp09", 1280, 359, 30, false)]
    [InlineData("vp09", 1280, 2161, 60, false)]
    [InlineData("vp09", 1280, 720, 0, false)]
    [InlineData("vp09", 1280, 720, 121, false)]
    [InlineData("vp09", 1280, 720, double.NaN, false)]
    public void ProbesOnlyLegalTracksRequiringTranscoding(string codec, int width, int height, double fps, bool eligible)
    {
        Assert.Equal(eligible, YouTubeFfmpeg.CanProbeHardwareEncoder(Video(codec) with { Width = width, Height = height, Fps = fps }));
    }

    [Theory]
    [InlineData(2160, 60, "52", "24M", "36M", "48M")]
    [InlineData(1440, 60, "51", "12M", "18M", "24M")]
    [InlineData(1080, 59.94, "42", "8M", "12M", "16M")]
    [InlineData(1080, 30.1, "42", "8M", "12M", "16M")]
    [InlineData(1080, 30, "41", "6M", "9M", "12M")]
    [InlineData(720, 60, "41", "4500k", "6500k", "9M")]
    [InlineData(360, 24, "41", "4500k", "6500k", "9M")]
    public void HardwareRateControlFollowsHeightAndFrameRate(int height, double fps, string level, string rate, string max, string buffer)
    {
        var args = YouTubeFfmpeg.HardwareEncodingArguments("h264_nvenc", height, fps);
        Assert.Equal(level, args[Array.IndexOf(args, "-level:v") + 1]);
        Assert.Equal(rate, args[Array.IndexOf(args, "-b:v") + 1]);
        Assert.Equal(max, args[Array.IndexOf(args, "-maxrate") + 1]);
        Assert.Equal(buffer, args[Array.IndexOf(args, "-bufsize") + 1]);
    }

    [Fact]
    public void SharedMpdOpensOnceAndSelectsExactRepresentations()
    {
        var video = Video() with { RepresentationId = "313" };
        var audio = Audio() with { Url = video.Url, UserAgent = video.UserAgent, RepresentationId = "140" };
        var args = Args(video, audio);
        Assert.Equal(1, args.Count(a => a == "-i"));
        Assert.Contains("0:v:m:id:313", args);
        Assert.Contains("0:a:m:id:140", args);
        Assert.DoesNotContain(args, arg => arg.StartsWith("-reconnect", StringComparison.Ordinal));
        Assert.Contains("-rw_timeout", args);
    }

    [Theory]
    [InlineData("Stream #0:0[0x100]: Video: h264 (High), yuv420p(tv), 3840x2160 [SAR 1:1 DAR 16:9], 59.94 fps, 60 tbr", "2160p60")]
    [InlineData("Stream #0:1: Video: h264, yuv420p, 854x480, 29.97 fps, 90k tbn", "480p")]
    [InlineData("output expected 3840x2160, 60 fps", null)]
    public void QualityComesFromInspectedVideoStream(string info, string? expected) =>
        Assert.Equal(expected, OutputQualityProbe.ParseVideo(info));

    [Fact]
    public void SignedUrlsAndRuntimeCookiesAreNeverReturned()
    {
        const string secret = "secret-fixture";
        var config = new ChannelConfig { Id = "test", Cookies = secret };
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(config));
        string diagnostic = $"[hls] HTTP error 403 https://example.invalid/signature/{secret}?x={secret}";
        Assert.Equal("YouTube 上游 HTTP 403：[hls] HTTP error 403 <url>", YouTubeFfmpeg.SafeDiagnostic(diagnostic));
        Assert.Null(YouTubeFfmpeg.SafeDiagnostic("Opening '/segment/signature/" + secret + "' for reading"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[matroska,webm @ 00000123] ")]
    public void StandaloneWebmResyncNoticeIsOmitted(string prefix)
    {
        const string notice = "Seek to desired resync point failed. Seeking to earliest point available instead.";
        Assert.Null(YouTubeFfmpeg.SafeDiagnostic(prefix + notice));
        Assert.Contains("Read timed out", YouTubeFfmpeg.SafeDiagnostic(prefix + notice + " Read timed out"));
        Assert.Contains("Invalid data", YouTubeFfmpeg.SafeDiagnostic(prefix + "Invalid data. " + notice));
    }

    [Theory]
    [InlineData("Invalid data    found when processing input", "媒体处理异常", "Invalid data found when processing input")]
    [InlineData("[h264_nvenc] Error while opening encoder", "兼容编码失败", "Error while opening encoder")]
    [InlineData("TLS handshake failed", "上游连接失败", "TLS handshake failed")]
    [InlineData("Connection reset by peer", "上游连接失败", "Connection reset by peer")]
    [InlineData("Write error: No space left on device", "磁盘空间不足", "No space left on device")]
    [InlineData("Read timed out", "请求超时", "Read timed out")]
    public void DiagnosticsKeepClassificationAndUsefulExcerpt(string raw, string category, string excerpt)
    {
        string? safe = YouTubeFfmpeg.SafeDiagnostic(raw);
        Assert.Contains(category, safe);
        Assert.Contains(excerpt, safe);
    }

    [Theory]
    [InlineData("HTTP/2 503 https://example.test/play/fixture-secret", "HTTP 503")]
    [InlineData("Failed request: Cookie: SID=fixture-secret; extra=fixture-secret", "<redacted>")]
    [InlineData("Invalid __Secure-3PAPISID=fixture-secret", "<redacted>")]
    [InlineData("Failed request: a_new_cookie_name=fixture-secret", "<redacted>")]
    [InlineData("HTTP error 403: Authorization: Bearer fixture-secret", "HTTP 403")]
    [InlineData("Failed URL with X-Goog-Signature=fixture-secret", "<redacted>")]
    [InlineData("Invalid signature/fixture-secret/", "<redacted>")]
    [InlineData("Failed with access_token = \"fixture-secret\"", "<redacted>")]
    [InlineData("Connection reset by peer 192.0.2.17", "<ip>")]
    [InlineData("Error connecting to [2001:db8::44]:443", "<ip>")]
    [InlineData("Error connecting to [fe80::30%eth0]", "<ip>")]
    [InlineData("Error connecting to ::ffff:192.0.2.17", "<ip>")]
    public void DiagnosticsScrubHeadersSignedFieldsAndNetworkAddresses(string raw, string marker)
    {
        string? safe = YouTubeFfmpeg.SafeDiagnostic(raw);
        Assert.Contains(marker, safe);
        foreach (string sensitive in new[] { "fixture-secret", "example.test", "192.0.2", "2001:db8", "fe80", "eth0", "::ffff" })
            Assert.DoesNotContain(sensitive, safe);
    }

    [Fact]
    public void DiagnosticsAreSingleLineAndBounded()
    {
        string? safe = YouTubeFfmpeg.SafeDiagnostic("Invalid data\n" + new string('x', 300));
        Assert.NotNull(safe);
        Assert.Equal(180, safe.Length);
        Assert.DoesNotContain('\n', safe);
    }
}
