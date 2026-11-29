using System.Globalization;
using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

public sealed class PlaybackTimelineTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);
    private const string First = "11111111111111111111111111111111", Second = "22222222222222222222222222222222";
    private readonly string _dir = Directory.CreateTempSubdirectory("playback-timeline-").FullName;
    private readonly PlaybackTimeline _timeline = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);
    private static string Name(string session, long sequence) => $"segment_{session}_{sequence:D10}.ts";
    private static string[] Published(string playlist) => playlist.Split('\n').Where(line => line.EndsWith(".ts")).ToArray();
    private static string[] Media(string playlist) => Published(playlist)
        .Select(file => file.StartsWith("clock-") ? file[(file.IndexOf('-', 6) + 1)..] : file).ToArray();
    private static long Tag(string playlist, string tag) => long.Parse(playlist.Split('\n')
        .Single(line => line.StartsWith(tag, StringComparison.Ordinal))[tag.Length..], CultureInfo.InvariantCulture);
    private static long RetryIndex(string name) => long.Parse(name.AsSpan(6, name.Length - 9), CultureInfo.InvariantCulture);

    private void WriteSource(string session, long start, int count, double writtenSeconds, int? missing = null, int duration = 3)
    {
        var lines = new List<string> { "#EXTM3U", "#EXT-X-VERSION:3", $"#EXT-X-TARGETDURATION:{duration}", $"#EXT-X-MEDIA-SEQUENCE:{start}" };
        for (int i = 0; i < count; i++)
        {
            string file = Name(session, start + i);
            if (i != missing) File.WriteAllText(Path.Combine(_dir, file), ((start + i) * duration * 90000L).ToString(CultureInfo.InvariantCulture));
            if (i == 0) lines.Add("#EXT-X-DISCONTINUITY");
            lines.Add($"#EXTINF:{duration}.000000,");
            lines.Add(file);
        }
        string path = Path.Combine(_dir, "stream.m3u8");
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, Start.AddSeconds(writtenSeconds).UtcDateTime);
    }

    private string? Render(string? id, double seconds, Func<string, bool>? verify = null, Func<string, PlaybackVideoCodec>? codec = null,
        Func<string, long?>? readClock = null) => _timeline.Render(_dir, id, Start.AddSeconds(seconds), verify ?? (_ => true),
            codec ?? (_ => PlaybackVideoCodec.Avc), readClock ?? (f => long.Parse(File.ReadAllText(f), CultureInfo.InvariantCulture)));
    private bool CanRead(string name, double seconds) => _timeline.TryGetSegment(name, Start.AddSeconds(seconds), out _, out _);

    [Fact]
    public void FirstViewerRequiresCurrentSessionAndFreshCompletedRealFile()
    {
        Assert.Null(Render(null, 0));
        WriteSource(First, 100, 1, 0, missing: 0);
        Assert.Null(Render(First, 0));
        WriteSource(First, 100, 1, 0);
        Assert.Null(Render(Second, 0));
        Assert.Null(Render(First, 30));
        Assert.Equal([Name(First, 100)], Media(Render(First, 0)!));
        Assert.True(_timeline.HasRecentViewer(Start));
    }

    [Fact]
    public void MediaKeepsAdvancingThroughExitAndReturnsAtTwoVerifiedRealSegments()
    {
        WriteSource(First, 21, 3, 0);
        string initial = Render(First, 0)!;
        Assert.Equal(21, Tag(initial, "#EXT-X-MEDIA-SEQUENCE:"));
        string outage = Render(null, 1)!;
        Assert.StartsWith("retry-", Media(outage)[^1]);
        long firstSlot = RetryIndex(Media(outage)[^1]);
        Assert.True(CanRead(Published(outage)[^1], 1));
        Assert.False(CanRead($"retry-{firstSlot + 1}.ts", 1));
        Assert.Equal(outage, Render(null, 2));
        long elapsedTicks = RetryMedia.GetDurationTicks90k(firstSlot) + RetryMedia.GetDurationTicks90k(firstSlot + 1);
        string later = Render(null, 1 + elapsedTicks / 90000d + 0.001)!;
        Assert.Equal(firstSlot + 2, RetryIndex(Media(later)[^1]));
        Assert.DoesNotContain("#EXT-X-ENDLIST", later);
        WriteSource(Second, 7, 1, 9);
        Assert.StartsWith("retry-", Media(Render(Second, 9)!)[^1]);
        WriteSource(Second, 7, 2, 10);
        Assert.StartsWith("retry-", Media(Render(Second, 10, file => !file.EndsWith(Name(Second, 7)))!)[^1]);
        WriteSource(Second, 8, 2, 13);
        string recovered = Render(Second, 13)!;
        Assert.Equal(new[] { Name(Second, 8), Name(Second, 9) }, Media(recovered)[^2..]);
        Assert.Equal(21, Tag(recovered, "#EXT-X-MEDIA-SEQUENCE:"));
        Assert.Equal(3, recovered.Split('\n').Count(line => line == "#EXT-X-DISCONTINUITY"));
        Assert.Equal(recovered, Render(Second, 14));
        Assert.Equal(recovered, Render(null, 11)); // Late reader from before the successful hand-off.
        var dates = recovered.Split('\n').Where(line => line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:"))
            .Select(line => DateTimeOffset.Parse(line["#EXT-X-PROGRAM-DATE-TIME:".Length..], CultureInfo.InvariantCulture)).ToArray();
        for (int i = 1; i < dates.Length; i++)
            Assert.True(dates[i] > dates[i - 1]);
        Assert.Contains(Name(First, 22), _timeline.GetRetainedSourceFiles(Start.AddSeconds(14)));
    }

    [Fact]
    public void TargetAndExistingUrisStayStableWhenReplacementSourceHasLongerGops()
    {
        WriteSource(First, 10, 3, 0);
        string initial = Render(First, 0)!;
        var target = Tag(initial, "#EXT-X-TARGETDURATION:");
        var outage = Render(null, 1)!;
        Assert.Equal(target, Tag(outage, "#EXT-X-TARGETDURATION:"));
        WriteSource(Second, 20, 2, 15, duration: 7);
        string recovered = Render(Second, 15)!;
        Assert.InRange(7L, 1L, target);
        Assert.Equal(target, Tag(recovered, "#EXT-X-TARGETDURATION:"));
        Assert.Equal(Media(initial), Media(recovered)[..3]);
        Assert.Equal(new[] { Name(Second, 20), Name(Second, 21) }, Media(recovered)[^2..]);
    }

    [Fact]
    public void PublishedMediaClocksJoinAcrossWrapOutageNewMuxerAndUnmarkedReset()
    {
        const long wrap = 1L << 33, mask = wrap - 1, duration = 270000;
        var clocks = new Dictionary<string, long>
        {
            [Name(First, 10)] = wrap - 90000, [Name(First, 11)] = 180000,
            [Name(Second, 20)] = 126000, [Name(Second, 21)] = 396600, [Name(Second, 22)] = 6000000
        };
        long? Read(string file) => clocks[Path.GetFileName(file)];
        long Mapped(string uri, int now)
        {
            Assert.True(_timeline.TryGetSegment(uri, Start.AddSeconds(now), out var original, out var offset));
            long sourceClock = original.StartsWith("retry-") ? RetryMedia.GetStartTicks90k(RetryIndex(original)) : clocks[original];
            return (sourceClock + offset) & mask;
        }

        WriteSource(First, 10, 2, 0);
        string[] first = Published(Render(First, 0, readClock: Read)!);
        Assert.Equal(new[] { Name(First, 10), Name(First, 11) }, first);
        Assert.Equal(180000, Mapped(first[1], 0)); // natural MPEG clock wrap kept both original URIs.
        string retryPlaylist = Render(null, 1, readClock: Read)!;
        string[] retry = Published(retryPlaylist);
        Assert.Equal(450000, Mapped(retry[^1], 1));
        long firstSlot = RetryIndex(Media(retryPlaylist)[^1]);
        string[] during = Published(Render(null, 5, readClock: Read)!);
        long afterFirst = 450000 + RetryMedia.GetDurationTicks90k(firstSlot);
        Assert.Equal(afterFirst, Mapped(during[^1], 5));

        WriteSource(Second, 20, 2, 10);
        string[] recovered = Published(Render(Second, 10, readClock: Read)!);
        long expected = afterFirst + RetryMedia.GetDurationTicks90k(firstSlot + 1);
        Assert.Equal(expected, Mapped(recovered[^2], 10));
        Assert.Equal(expected + duration + 600, Mapped(recovered[^1], 10)); // genuine short DTS variation is preserved.
        Assert.StartsWith("clock-", recovered[^2]);
        string[] priorUris = [.. recovered];
        WriteSource(Second, 20, 3, 13);
        string newTimeline = Render(Second, 13, readClock: Read)!;
        string[] afterReset = Published(newTimeline);
        Assert.Equal(priorUris, afterReset[..^1]);
        Assert.Equal(expected + 2 * duration + 600, Mapped(afterReset[^1], 13));
        Assert.Contains(Name(Second, 21), _timeline.GetRetainedSourceFiles(Start.AddSeconds(13)));
        Assert.False(CanRead("clock-1-" + Name(Second, 20), 13));
    }

    [Fact]
    public void RetryPlaylistAdvertisesEachSlicesActualVideoDurationAndReturnsAtItsEnd()
    {
        const long mask = (1L << 33) - 1;
        WriteSource(First, 10, 1, 0);
        Render(First, 0);
        Render(null, 1);
        string playlist = Render(null, 18.1)!;
        var lines = playlist.Split('\n');
        var durations = new List<long>();
        long expectedClock = 11 * 270000;
        for (int i = 1; i < lines.Length; i++)
        {
            if (!lines[i].Contains("retry-", StringComparison.Ordinal)) continue;
            Assert.True(_timeline.TryGetSegment(lines[i], Start.AddSeconds(18.1), out var raw, out long offset));
            long rawClock = RetryMedia.GetStartTicks90k(RetryIndex(raw));
            Assert.Equal(expectedClock, (rawClock + offset) & mask);
            Assert.StartsWith("#EXTINF:", lines[i - 1]);
            double advertised = double.Parse(lines[i - 1]["#EXTINF:".Length..^1], CultureInfo.InvariantCulture);
            long ticks = (long)Math.Round(advertised * 90000);
            Assert.Contains(ticks, new[] { 204 * 1500L, 205 * 1500L });
            Assert.Equal(RetryMedia.GetDurationTicks90k(RetryIndex(raw)), ticks);
            durations.Add(ticks);
            expectedClock += ticks;
        }
        Assert.Equal(6, durations.Count);
        Assert.Equal(1024 * 1500L, durations.Take(5).Sum());
        WriteSource(Second, 8, 2, 19);
        string restored = Published(Render(Second, 19)!)[^2];
        Assert.True(_timeline.TryGetSegment(restored, Start.AddSeconds(19), out var real, out long shift));
        Assert.Equal(Name(Second, 8), real);
        Assert.Equal(expectedClock, (8 * 270000 + shift) & mask);
    }

    [Fact]
    public void RetryMediaMatchesPublishedCodecAndIsReadOncePerSourceGeneration()
    {
        int reads = 0;
        PlaybackVideoCodec Codec(string file)
        {
            reads++;
            return Path.GetFileName(file).StartsWith($"segment_{First}_") ? PlaybackVideoCodec.Hevc : PlaybackVideoCodec.Avc;
        }
        WriteSource(First, 100, 2, 0);
        Render(First, 0, codec: Codec);
        WriteSource(First, 100, 5, 8);
        Render(First, 8, codec: Codec);
        string h265 = Published(Render(null, 9, codec: Codec)!)[^1];
        Assert.Contains("retry-hevc-", h265);
        Assert.True(CanRead(h265, 9));
        Assert.False(CanRead(h265.Replace("retry-hevc-", "retry-"), 9));
        Assert.Equal(1, reads);
        WriteSource(Second, 30, 2, 16);
        Render(Second, 16, codec: Codec);
        string avc = Published(Render(null, 17, codec: Codec)!)[^1];
        Assert.True(CanRead(avc, 17));
        Assert.False(CanRead(avc.Replace("retry-", "retry-hevc-"), 17));
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnrecognizedOrAudioOnlySourceWaitsWithoutInsertingIncompatibleVideo(bool knownUnsupported)
    {
        PlaybackVideoCodec Codec(string _) => knownUnsupported ? PlaybackVideoCodec.Unsupported : PlaybackVideoCodec.Unknown;
        WriteSource(First, 100, 2, 0);
        var initial = Render(First, 0, codec: Codec);
        Assert.Equal(initial, Render(null, 10, codec: Codec));
        Assert.Equal(initial, Render(null, 60, codec: Codec));
        WriteSource(Second, 200, 1, 62);
        var recovered = Assert.IsType<string>(Render(Second, 62, verify: _ => false, codec: Codec));
        Assert.Equal(Name(Second, 200), Media(recovered)[^1]);
        Assert.DoesNotContain("retry-", recovered);
        Assert.Equal(2, recovered.Split('\n').Count(line => line == "#EXT-X-DISCONTINUITY"));
    }

    [Fact]
    public void RecoveryWaitsForReadableVideoClockAndKeepsOlderPublishedAlias()
    {
        WriteSource(First, 100, 2, 0);
        Render(First, 0);
        string retry = Published(Render(null, 1)!)[^1];
        WriteSource(Second, 200, 2, 9);
        var waiting = Media(Render(Second, 9, readClock: _ => null)!);
        Assert.StartsWith("retry-", waiting[^1]);
        WriteSource(Second, 201, 2, 13);
        var playable = Published(Render(Second, 13)!);
        Assert.StartsWith("clock-", playable[^1]);
        Assert.True(CanRead(retry, 13));
        Assert.True(_timeline.TryGetSegment(playable[^1], Start.AddSeconds(13), out var original, out var offset));
        Assert.Equal(Name(Second, 202), original);
        Assert.NotEqual(0L, offset);

        // A new presentation of the very same source file uses its original clock.
        var newViewer = new PlaybackTimeline();
        var fresh = newViewer.Render(_dir, Second, Start.AddSeconds(13), _ => true, _ => PlaybackVideoCodec.Avc,
            f => long.Parse(File.ReadAllText(f), CultureInfo.InvariantCulture));
        Assert.Equal(original, Published(fresh!)[^1]);
        Assert.DoesNotContain(playable[^1], fresh);
    }

    [Fact]
    public void StalledLiveProcessOnlyRecoversAtNewSequenceAndVerificationIsShared()
    {
        WriteSource(First, 1000, 3, 0);
        string initial = Render(First, 0)!;
        Assert.Equal(initial, Render(First, 6));
        Assert.StartsWith("retry-", Media(Render(First, 12)!)[^1]);
        WriteSource(First, 1000, 3, 13); // Rewritten playlist, same tail.
        Assert.StartsWith("retry-", Media(Render(First, 13)!)[^1]);
        WriteSource(First, 1000, 4, 14);
        Assert.StartsWith("retry-", Media(Render(First, 14)!)[^1]);
        WriteSource(First, 1000, 5, 15);
        int checks = 0;
        Parallel.For(0, 12, _ => {
            var playlist = Render(First, 15, file => { Interlocked.Increment(ref checks); return true; });
            Assert.Equal(Name(First, 1004), Media(playlist!)[^1]);
        });
        Assert.Equal(2, checks);
        Assert.Equal(1, Media(Render(First, 15)!).Count(f => f == Name(First, 1003)));
    }

    [Fact]
    public void EvictionAdvancesSequenceAndPreservesPreviouslyPublishedMediaDuringGrace()
    {
        WriteSource(First, 100, 15, 0);
        Render(First, 0);
        string firstOutage = Render(null, 1)!;
        var uri = Published(firstOutage)[^1];
        string longOutage = Render(null, 71)!;
        var media = Media(longOutage);
        Assert.Equal(15, media.Length);
        Assert.All(media, file => Assert.StartsWith("retry-", file));
        Assert.Equal(21 + 100, Tag(longOutage, "#EXT-X-MEDIA-SEQUENCE:"));
        Assert.Equal(2, Tag(longOutage, "#EXT-X-DISCONTINUITY-SEQUENCE:"));
        Assert.True(CanRead(uri, 80));
        Assert.Contains(Name(First, 101), _timeline.GetRetainedSourceFiles(Start.AddSeconds(80)));
        Assert.False(CanRead(uri, 201));
        Assert.Empty(_timeline.GetRetainedSourceFiles(Start.AddSeconds(201)));
    }

    [Fact]
    public void ExplicitEndAndViewerExpiryDoNotKeepPublishingAnOutage()
    {
        WriteSource(First, 32, 2, 0);
        Render(First, 0);
        Render(null, 2);
        Assert.False(_timeline.HasRecentViewer(Start.AddSeconds(124)));
        Assert.Null(Render(null, 124));
        Assert.Null(_timeline.Finish(Start.AddSeconds(124)));
        var other = new PlaybackTimeline();
        Assert.NotNull(other.Render(_dir, First, Start, _ => true));
        string? final = other.Finish(Start.AddSeconds(2));
        Assert.EndsWith("#EXT-X-ENDLIST\n", final);
        Assert.Null(other.Render(_dir, null, Start.AddSeconds(3), _ => true));
        Assert.Equal(final, other.Finish(Start.AddSeconds(4)));
        var abandoned = new PlaybackTimeline();
        Assert.NotNull(abandoned.Render(_dir, First, Start, _ => true));
        Assert.Null(abandoned.Finish(Start.AddSeconds(125)));
    }
}
