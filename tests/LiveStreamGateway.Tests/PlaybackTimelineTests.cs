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

    private void WriteSource(string session, long start, int count, double writtenSeconds, int? missing = null, int duration = 3,
        string manifestName = "stream.m3u8")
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
        string path = Path.Combine(_dir, manifestName);
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, Start.AddSeconds(writtenSeconds).UtcDateTime);
    }

    private string? Render(string? id, double seconds, Func<string, bool>? verify = null, Func<string, PlaybackVideoCodec>? codec = null,
        Func<string, long?>? readClock = null, bool offline = false, bool sourceError = false,
        Func<PlaybackVideoCodec, PlaybackVideoCodec, bool, string?>? select = null, bool waking = false, bool verifyOpening = false) =>
            _timeline.Render(_dir, id, Start.AddSeconds(seconds), verify ?? (_ => true),
                codec ?? (_ => PlaybackVideoCodec.Avc), readClock ?? (f => long.Parse(File.ReadAllText(f), CultureInfo.InvariantCulture)),
                confirmedOffline: offline, sourceError: sourceError, selectCompatibleSession: select, waking: waking, verifyOpening: verifyOpening);
    private bool CanRead(string name, double seconds) => _timeline.TryGetSegment(name, Start.AddSeconds(seconds), out _, out _);

    [Fact]
    public void WakingOpensWithTwoReadablePartsAndOnlyAppendsWhenTheLastPartIsDue()
    {
        string opening = Render(null, 0, waking: true)!;
        Assert.Equal(2, Media(opening).Length);
        Assert.All(Media(opening), file => Assert.StartsWith("waking-", file));
        Assert.All(Published(opening), file => Assert.True(CanRead(file, 0)));
        var durations = opening.Split('\n').Where(line => line.StartsWith("#EXTINF:"))
            .Select(line => double.Parse(line[8..^1], CultureInfo.InvariantCulture)).ToArray();
        Assert.InRange(durations.Sum(), 6.8, 6.84);
        Assert.Equal(8, Tag(opening, "#EXT-X-TARGETDURATION:"));
        Assert.Equal(opening, Render(null, durations[^1] - 0.001, waking: true));
        Assert.Equal(3, Media(Render(null, durations[^1] + 0.001, waking: true)!).Length);
    }

    [Fact]
    public void WakingHandsOffOnOneDecodableNativePartWithAClockBeforeAppendingMoreSlate()
    {
        string opening = Render(null, 0, waking: true)!;
        WriteSource(First, 19, 1, 1);
        Assert.Equal(opening, Render(First, 1, verify: _ => false));
        WriteSource(First, 20, 1, 2);
        Assert.Equal(opening, Render(First, 2, readClock: _ => null));
        string live = Render(First, 4)!;
        Assert.Equal(Media(opening), Media(live)[..^1]);
        Assert.Equal(Name(First, 20), Media(live)[^1]);
        Assert.False(_timeline.IsShowingSlate(Start.AddSeconds(4)));
        Assert.Equal(live, Render(First, 5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitingOrWakingSelectsTheMostRecentVerifiedPairWhenMultiplePartsAreAvailable(bool offlineFirst)
    {
        string opening = Render(null, 0, waking: true)!;
        string prefix = "waking-";
        if (offlineFirst)
        {
            prefix = "waiting-";
            string waiting = Render(null, 4, offline: true)!;
            Assert.StartsWith(prefix, Media(waiting)[^1]);
            Assert.DoesNotContain("#EXT-X-ENDLIST", waiting);
        }
        WriteSource(First, 20, 2, 6);
        Assert.StartsWith(prefix, Media(Render(First, 6, path => !path.EndsWith(Name(First, 21)))!)[^1]);
        WriteSource(First, 21, 3, 8);
        string live = Render(First, 8)!;
        Assert.Equal([Name(First, 22), Name(First, 23)], Media(live)[^2..]);
        Assert.DoesNotContain("#EXT-X-ENDLIST", live);
        Assert.Equal(Tag(opening, "#EXT-X-MEDIA-SEQUENCE:"), Tag(live, "#EXT-X-MEDIA-SEQUENCE:"));
    }

    [Theory]
    [InlineData("decoder")]
    [InlineData("clock")]
    [InlineData("codec")]
    [InlineData("discontinuity")]
    public void WakingCanUseTheIndependentTailWhenThePrecedingPartCannotJoin(string issue)
    {
        string opening = Render(null, 0, waking: true)!;
        WriteSource(First, 20, 2, 1);
        if (issue == "discontinuity")
        {
            var manifest = Path.Combine(_dir, "stream.m3u8");
            var lines = File.ReadAllLines(manifest).ToList();
            lines.Insert(lines.IndexOf(Name(First, 21)) - 1, "#EXT-X-DISCONTINUITY");
            File.WriteAllLines(manifest, lines);
            File.SetLastWriteTimeUtc(manifest, Start.AddSeconds(1).UtcDateTime);
        }
        string previous = Name(First, 20);
        bool Verify(string path) => issue != "decoder" || !path.EndsWith(previous);
        PlaybackVideoCodec Codec(string path) => issue == "codec" && path.EndsWith(previous) ? PlaybackVideoCodec.Hevc : PlaybackVideoCodec.Avc;
        long? Clock(string path) => issue == "clock" && path.EndsWith(previous) ? null : 100000;
        Assert.Equal(opening, Render(First, 1, Verify, Codec, _ => null));
        string live = Render(First, 2, Verify, Codec, Clock)!;
        Assert.Equal(Media(opening), Media(live)[..^1]);
        Assert.Equal(Name(First, 21), Media(live)[^1]);
        Assert.Equal(live, Render(First, 3, Verify, Codec, Clock));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WakingRequiresTwoVerifiedCompatibilityOutputParts(bool longGop)
    {
        Render(null, 0, waking: true);
        int duration = longGop ? 12 : 3;
        PlaybackVideoCodec Codec(string file) => longGop || Path.GetFileName(file).StartsWith($"segment_{Second}")
            ? PlaybackVideoCodec.Avc : PlaybackVideoCodec.Hevc;
        string Select(PlaybackVideoCodec input, PlaybackVideoCodec target, bool shorten)
        {
            Assert.Equal(longGop ? target : PlaybackVideoCodec.Hevc, input);
            Assert.Equal(longGop, shorten);
            return Second;
        }
        string manifest = $"compat-{Second}.m3u8";
        WriteSource(First, 20, 1, 1, duration: duration);
        WriteSource(Second, 5, 1, 1, manifestName: manifest);
        Assert.StartsWith("waking-", Media(Render(First, 1, codec: Codec, select: Select)!)[^1]);
        WriteSource(First, 20, 2, 2, duration: duration);
        Assert.StartsWith("waking-", Media(Render(First, 2, codec: Codec, select: Select)!)[^1]);
        WriteSource(Second, 5, 2, 3, manifestName: manifest);
        Assert.Equal([Name(Second, 5), Name(Second, 6)], Media(Render(First, 3, codec: Codec, select: Select)!)[^2..]);
    }

    [Fact]
    public void DirectWakeOnlyPublishesThePartVerifiedDuringTheFirstRequest()
    {
        WriteSource(First, 20, 1, 0);
        Assert.Null(Render(First, 0, verify: _ => false, verifyOpening: true));
        WriteSource(First, 20, 2, 1);
        Assert.Null(Render(First, 1, readClock: _ => null, verifyOpening: true));
        Assert.False(_timeline.HasStarted);
        string live = Render(First, 2, verifyOpening: true)!;
        Assert.Equal([Name(First, 21)], Media(live));
        Assert.DoesNotContain("waking-", live);
    }

    [Fact]
    public void FailedWakeShowsRetryThenClosesWhenEnded()
    {
        Assert.StartsWith("waking-", Media(Render(null, 0, waking: true)!)[^1]);
        string retry = Render(null, 4, sourceError: true)!;
        Assert.StartsWith("retry-", Media(retry)[^1]);
        Assert.Single(retry.Split('\n'), line => line == "#EXT-X-DISCONTINUITY");
        Assert.EndsWith("#EXT-X-ENDLIST\n", _timeline.Finish(Start.AddSeconds(5)));
    }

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
    public void ConfirmedOfflineColdTuneHasUsableWindowSharedByViewersAndAdvancesForHours()
    {
        Assert.Null(Render(null, 0, sourceError: true));
        string initial = Render(null, 0, offline: true)!;
        Assert.Equal(8, Media(initial).Length);
        Assert.Equal(initial, Render(null, 0, offline: true));
        Assert.DoesNotContain("#EXT-X-ENDLIST", initial);
        Assert.All(Media(initial), file => Assert.Matches(@"^waiting-\d+\.ts$", file));
        var seconds = initial.Split('\n').Where(line => line.StartsWith("#EXTINF:")).Sum(
            line => double.Parse(line[8..^1], CultureInfo.InvariantCulture));
        Assert.True(seconds >= 3 * Tag(initial, "#EXT-X-TARGETDURATION:"));
        Assert.All(Published(initial), name => Assert.True(CanRead(name, 1)));
        string manifest = initial;
        for (int at = 30; at <= 10800; at += 30)
            manifest = Render(null, at, offline: true)!;
        Assert.Equal(15, Media(manifest).Length);
        Assert.True(Tag(manifest, "#EXT-X-MEDIA-SEQUENCE:") > Tag(initial, "#EXT-X-MEDIA-SEQUENCE:") + 3000);
        Assert.DoesNotContain("#EXT-X-DISCONTINUITY\n", manifest);
        Assert.All(Published(manifest), name => Assert.True(CanRead(name, 10800)));
        Assert.False(CanRead(Published(initial)[^1], 10800));
        Assert.Empty(_timeline.GetRetainedSourceFiles(Start.AddHours(3)));
        Assert.Null(Render(null, 11000));
        Assert.False(_timeline.HasRecentViewer(Start.AddSeconds(11000)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineToBroadcastNeedsVerifiedPairAndAlignsClocksForTheRememberedCodec(bool hevc)
    {
        const long mask = (1L << 33) - 1;
        PlaybackVideoCodec SourceCodec(string _) => hevc ? PlaybackVideoCodec.Hevc : PlaybackVideoCodec.Avc;
        if (hevc)
        {
            WriteSource(Second, 100, 2, -200);
            Assert.NotNull(Render(Second, -200, codec: SourceCodec));
        }
        var waiting = Render(null, 0, offline: true)!;
        WriteSource(First, 10, 1, 1);
        Assert.Equal(waiting, Render(First, 1, codec: SourceCodec));
        WriteSource(First, 10, 2, 2);
        Assert.Equal(waiting, Render(First, 2, file => !file.EndsWith(Name(First, 10)), SourceCodec));
        WriteSource(First, 11, 2, 8);
        string recovered = Render(First, 8, codec: SourceCodec)!;
        string[] published = Published(recovered);
        Assert.Equal(Published(waiting), published[..^2]);
        Assert.Equal([Name(First, 11), Name(First, 12)], Media(recovered)[^2..]);
        Assert.True(_timeline.TryGetSegment(published[^3], Start.AddSeconds(8), out string waitingFile, out long waitingOffset));
        long waitingSlot = long.Parse(Path.GetFileNameWithoutExtension(waitingFile).Split('-')[^1], CultureInfo.InvariantCulture);
        Assert.True(_timeline.TryGetSegment(published[^2], Start.AddSeconds(8), out _, out long realOffset));
        Assert.Equal((RetryMedia.GetStartTicks90k(waitingSlot) + waitingOffset + RetryMedia.GetDurationTicks90k(waitingSlot)) & mask,
            (11 * 270000L + realOffset) & mask);
        Assert.Single(recovered.Split('\n'), line => line == "#EXT-X-DISCONTINUITY");
        Assert.Equal(SourceCodec(""), _timeline.LastLiveCodec);
        string next = Render(null, 10)!;
        Assert.StartsWith(hevc ? "retry-hevc-" : "retry-", Media(next)[^1]);
        // Confirmed offline has different wording from a transport error. Already published URLs stay available.
        string offline = Render(null, 15, offline: true)!;
        Assert.StartsWith(hevc ? "waiting-hevc-" : "waiting-", Media(offline)[^1]);
        Assert.True(CanRead(Published(next)[^1], 15));
        Assert.StartsWith(hevc ? "retry-hevc-" : "retry-", Media(Render(null, 19, sourceError: true)!)[^1]);
        Assert.Null(Render(null, 200));
        string coldAgain = Render(null, 201, offline: true)!;
        Assert.All(Media(coldAgain), file => Assert.StartsWith(hevc ? "waiting-hevc-" : "waiting-", file));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DifferentNativeCodecOnlyPublishesCompatibleOutputUntilTheViewerLeaves(bool hevcWait)
    {
        var waitingCodec = hevcWait ? PlaybackVideoCodec.Hevc : PlaybackVideoCodec.Avc;
        var nativeCodec = hevcWait ? PlaybackVideoCodec.Avc : PlaybackVideoCodec.Hevc;
        if (hevcWait)
        {
            WriteSource(Second, 40, 2, -200);
            Assert.NotNull(Render(Second, -200, codec: _ => waitingCodec));
        }
        Assert.NotNull(Render(null, 0, offline: true));
        PlaybackVideoCodec Codec(string file) => Path.GetFileName(file).StartsWith("segment_" + Second)
            ? waitingCodec : nativeCodec;
        string Select(PlaybackVideoCodec input, PlaybackVideoCodec target, bool shortenGops)
        {
            Assert.Equal(nativeCodec, input);
            Assert.Equal(waitingCodec, target);
            Assert.False(shortenGops);
            return Second;
        }
        WriteSource(First, 100, 2, 2);
        Assert.StartsWith("waiting-", Media(Render(First, 2, codec: Codec, select: Select)!)[^1]);
        string compatManifest = $"compat-{Second}.m3u8";
        WriteSource(Second, 15, 1, 3, manifestName: compatManifest);
        Assert.StartsWith("waiting-", Media(Render(First, 3, codec: Codec, select: Select)!)[^1]);
        WriteSource(Second, 15, 2, 6, manifestName: compatManifest);
        string live = Render(First, 6, codec: Codec, select: Select)!;
        Assert.Equal([Name(Second, 15), Name(Second, 16)], Media(live)[^2..]);
        Assert.DoesNotContain(Name(First, 100), live);
        Assert.Equal(nativeCodec, _timeline.LastLiveCodec);
        string next = Media(Render(null, 9, offline: true)!)[^1];
        Assert.Equal(hevcWait, next.Contains("-hevc-"));
        string cold = Media(Render(null, 160, offline: true)!)[^1];
        Assert.Equal(!hevcWait, cold.Contains("-hevc-"));
        WriteSource(First, 200, 2, 300);
        string fresh = Render(First, 300, codec: Codec, select: (_, _, _) => throw new Exception("No active waiting viewer"))!;
        Assert.Equal([Name(First, 200), Name(First, 201)], Media(fresh));
    }

    [Theory]
    [InlineData("8.499", false)]
    [InlineData("8.500", true)]
    [InlineData("12.000", true)]
    public void WaitingPlaylistKeepsTargetAndNormalizesOnlyOverlongRealSegments(string duration, bool convert)
    {
        string opening = Render(null, 0, offline: true)!;
        var target = Tag(opening, "#EXT-X-TARGETDURATION:");
        Assert.Equal(8, target);
        WriteSource(First, 3, 2, 2, duration: 12);
        var file = Path.Combine(_dir, "stream.m3u8");
        File.WriteAllText(file, File.ReadAllText(file).Replace("#EXTINF:12.000000", "#EXTINF:" + duration));
        File.SetLastWriteTimeUtc(file, Start.AddSeconds(2).UtcDateTime);
        string Select(PlaybackVideoCodec input, PlaybackVideoCodec output, bool shorten)
        {
            Assert.Equal(input, output);
            Assert.Equal(convert, shorten);
            return Second;
        }
        string pending = Render(First, 2, select: Select)!;
        Assert.Equal(target, Tag(pending, "#EXT-X-TARGETDURATION:"));
        if (!convert)
        {
            Assert.Equal(Name(First, 4), Media(pending)[^1]);
            return;
        }
        Assert.StartsWith("waiting-", Media(pending)[^1]);
        WriteSource(Second, 42, 2, 4, manifestName: $"compat-{Second}.m3u8");
        string converted = Render(First, 4, select: Select)!;
        Assert.Equal(Name(Second, 43), Media(converted)[^1]);
        Assert.DoesNotContain(Name(First, 3), converted);
        Assert.Equal(converted, Render(First, 14, select: Select)); // healthy 12s input cadence, short output segments
        WriteSource(First, 11, 2, 16, duration: 3);
        Render(First, 16, select: Select); // Compatibility continues for the same tuned viewer.
    }

    [Fact]
    public void CompatibilityInputFeedsTwoNearLiveEdgeThenOnlyNewCompletedNativeParts()
    {
        WriteSource(First, 20, 9, 0);
        var first = PlaybackTimeline.ReadCompatibilityInput(_dir, First, null);
        Assert.Equal([27L, 28L], first.Select(p => p.Sequence));
        Assert.Empty(PlaybackTimeline.ReadCompatibilityInput(_dir, First, 28));
        WriteSource(First, 26, 6, 3, missing: 3);
        Assert.Equal([30L, 31L], PlaybackTimeline.ReadCompatibilityInput(_dir, First, 28).Select(p => p.Sequence));
        WriteSource(Second, 50, 2, 6);
        Assert.Empty(PlaybackTimeline.ReadCompatibilityInput(_dir, First, 31));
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

    [Fact]
    public void ColdWaitingStartsAtLowClockInsteadOfRandomHighWrapRegion()
    {
        const long mask = (1L << 33) - 1;
        string initial = Render(null, 0, offline: true)!;
        string first = Published(initial)[0];
        Assert.True(_timeline.TryGetSegment(first, Start, out string source, out long offset));
        long slot = long.Parse(Path.GetFileNameWithoutExtension(source).Split('-')[^1], CultureInfo.InvariantCulture);
        long outputStart = (RetryMedia.GetStartTicks90k(slot) + offset) & mask;
        Assert.Equal(PlaybackTimeline.InitialWaitingClock, outputStart);
    }

    [Fact]
    public void RestartCheckpointPreservesMonotonicClockWithinViewerTimeoutAndResetsWhenStale()
    {
        const long mask = (1L << 33) - 1;
        string checkpoint = Path.Combine(_dir, "timeline-clock.json");
        var before = new PlaybackTimeline(checkpointPath: checkpoint);
        WriteSource(First, 100, 3, 0);
        // 模拟前一个进程时钟已经推到约 300 秒（27,000,000 ticks）
        Assert.NotNull(before.Render(_dir, First, Start, _ => true, _ => PlaybackVideoCodec.Avc, _ => 27_000_000L));
        before.FlushCheckpoint();
        Assert.True(File.Exists(checkpoint));

        // 10 秒后网关重启，新 FFmpeg 的原始时钟从 1.4 秒（126,000 ticks）起步。
        WriteSource(Second, 110, 2, 10);
        var after = new PlaybackTimeline(checkpointPath: checkpoint);
        string resumed = after.Render(_dir, Second, Start.AddSeconds(10), _ => true, _ => PlaybackVideoCodec.Avc,
            file => file.EndsWith(Name(Second, 110)) ? 126_000L : 396_000L)!;
        string firstUri = Published(resumed)[0];
        Assert.StartsWith("clock-", firstUri);
        Assert.True(after.TryGetSegment(firstUri, Start.AddSeconds(10), out _, out long offset));
        long mappedStart = (126_000L + offset) & mask;
        // 必须严格大于重启前已推过的时钟，绝不回退到 126,000。
        Assert.True(mappedStart > 27_000_000L);
        Assert.True(mappedStart < (1L << 32));

        // 超过 ViewerTimeout（2 分钟）后的冷启动不应复用过期断点。
        var cold = new PlaybackTimeline(checkpointPath: checkpoint);
        WriteSource(Second, 200, 2, 180);
        string coldPlaylist = cold.Render(_dir, Second, Start.AddSeconds(180), _ => true, _ => PlaybackVideoCodec.Avc, _ => 126_000L)!;
        Assert.Equal(Name(Second, 200), Published(coldPlaylist)[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReorderedSlateHandoffPreservesRealTsAudioAndVideoClocks(bool waking)
    {
        const long mask = (1L << 33) - 1;
        // 使用真实内嵌 TS 素材验证 TryReadClockBounds + 音视频双轨单调对齐。
        byte[] slate0 = RetryMedia.GetSegment(0, hevc: false, waiting: false, reorder: true);
        string f0 = Path.Combine(_dir, Name(First, 10));
        File.WriteAllBytes(f0, slate0);
        Assert.True(TimedTransportStream.TryReadClockBounds(f0, out var b0));
        Assert.True(b0.FirstAudioPts.HasValue);
        Assert.True(b0.LastAudioEnd.HasValue);

        // FFmpeg marks the first segment of a new HLS session as a discontinuity.
        var lines = new List<string>
        {
            "#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-TARGETDURATION:4", "#EXT-X-MEDIA-SEQUENCE:10",
            "#EXT-X-DISCONTINUITY",
            FormattableString.Invariant($"#EXTINF:{RetryMedia.GetDurationTicks90k(0) / 90000d:F6},"), Name(First, 10)
        };
        if (!waking)
        {
            File.WriteAllBytes(Path.Combine(_dir, Name(First, 11)), RetryMedia.GetSegment(1, hevc: false, waiting: false, reorder: true));
            lines.Add(FormattableString.Invariant($"#EXTINF:{RetryMedia.GetDurationTicks90k(1) / 90000d:F6},"));
            lines.Add(Name(First, 11));
        }
        string manifestPath = Path.Combine(_dir, "stream.m3u8");
        File.WriteAllLines(manifestPath, lines);
        File.SetLastWriteTimeUtc(manifestPath, Start.UtcDateTime);

        var timeline = new PlaybackTimeline();
        string opening = timeline.Render(_dir, null, Start, PlaybackSegmentValidation.CanResume,
            confirmedOffline: !waking, useReorderedAvcSlate: true, waking: waking)!;
        Assert.True(Tag(opening, "#EXT-X-MEDIA-SEQUENCE:") >= Start.ToUnixTimeSeconds());
        Assert.All(Media(opening), file => Assert.StartsWith(waking ? "waking-reorder-" : "waiting-reorder-", file));
        string lastSlateUri = Published(opening)[^1];
        Assert.True(timeline.TryGetSegment(lastSlateUri, Start, out string slateFile, out long slateOffset));
        long slateSlot = long.Parse(Path.GetFileNameWithoutExtension(slateFile).Split('-')[^1], CultureInfo.InvariantCulture);
        long slateEnd = (RetryMedia.GetStartTicks90k(slateSlot) + slateOffset + RetryMedia.GetDurationTicks90k(slateSlot)) & mask;

        File.SetLastWriteTimeUtc(manifestPath, Start.AddSeconds(2).UtcDateTime);
        string resumed = timeline.Render(_dir, First, Start.AddSeconds(2), PlaybackSegmentValidation.CanResume,
            useReorderedAvcSlate: true)!;
        string liveUri = Published(resumed).Single(uri => uri.EndsWith(Name(First, 10), StringComparison.Ordinal));
        Assert.True(timeline.TryGetSegment(liveUri, Start.AddSeconds(2), out _, out long liveOffset));
        long mappedVideo = (b0.FirstVideoDts + liveOffset) & mask;
        long mappedAudio = (b0.FirstAudioPts!.Value + liveOffset) & mask;
        Assert.True(TimedTransportStream.ClockDiff(mappedVideo, slateEnd) >= 0);
        Assert.True(TimedTransportStream.ClockDiff(mappedAudio, slateEnd) >= 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void WakingHandoffUsesTheActualAacEndOfEveryPublishedPhase(int phase)
    {
        const long mask = (1L << 33) - 1;
        long slot = 500_000_000L + phase;
        var at = DateTimeOffset.FromUnixTimeMilliseconds((long)(slot * (RetryMedia.NominalDurationSeconds * 1000)) + 20);
        foreach (var (hevc, reorder) in new[] { (false, false), (false, true), (true, false) })
        {
            var timeline = new PlaybackTimeline(hevc ? PlaybackVideoCodec.Hevc : PlaybackVideoCodec.Avc);
            string[] opening = Published(timeline.Render(_dir, null, at, PlaybackSegmentValidation.CanResume,
                useReorderedAvcSlate: reorder, waking: true)!);
            Assert.Equal(2, opening.Length);
            Assert.True(timeline.TryGetSegment(opening[0], at, out _, out long priorOffset));
            Assert.True(timeline.TryGetSegment(opening[1], at, out string lastSlate, out long slateOffset));
            Assert.EndsWith($"-{slot}.ts", lastSlate);
            Assert.Equal(priorOffset, slateOffset); // No phase-dependent correction between consecutive waking parts.

            string slatePath = Path.Combine(_dir, "last-waking.ts");
            File.WriteAllBytes(slatePath, RetryMedia.GetSegment(slot, hevc, PlaybackSlate.Waking, reorder));
            Assert.True(TimedTransportStream.TryReadClockBounds(slatePath, out var slateBounds));
            long audioEnd = (slateBounds.LastAudioEnd!.Value + slateOffset) & mask;
            long videoEnd = (slateBounds.LastVideoEnd + slateOffset) & mask;

            // Use live input with no audio lead so the previous phase's final AAC packet is the binding limit.
            int count = phase % 2 == 0 ? 2 : 1;
            WriteSource(First, 30, count, 0);
            for (int n = 0; n < count; n++)
                File.WriteAllBytes(Path.Combine(_dir, Name(First, 30 + n)), RetryMedia.GetSegment(n, hevc));
            File.SetLastWriteTimeUtc(Path.Combine(_dir, "stream.m3u8"), at.AddSeconds(1).UtcDateTime);
            var resumed = Published(timeline.Render(_dir, First, at.AddSeconds(1), PlaybackSegmentValidation.CanResume,
                useReorderedAvcSlate: reorder)!);
            Assert.Equal(2 + count, resumed.Length);
            Assert.True(timeline.TryGetSegment(resumed[2], at.AddSeconds(1), out string firstLive, out long liveOffset));
            Assert.Equal(Name(First, 30), firstLive);
            Assert.True(TimedTransportStream.TryReadClockBounds(Path.Combine(_dir, firstLive), out var liveBounds));
            Assert.Equal(audioEnd, (liveBounds.FirstAudioPts!.Value + liveOffset) & mask);
            Assert.True(TimedTransportStream.ClockDiff((liveBounds.FirstVideoDts + liveOffset) & mask, videoEnd) >= 0);
        }
    }

    [Fact]
    public void ContinuousRealTsSegmentsNeverEmitSpuriousDiscontinuityOrClockShift()
    {
        var manifestPath = Path.Combine(_dir, "stream.m3u8");
        var lines = new List<string> { "#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-TARGETDURATION:4", "#EXT-X-MEDIA-SEQUENCE:10" };
        for (int i = 0; i < 4; i++)
        {
            string name = Name(First, 10 + i);
            File.WriteAllBytes(Path.Combine(_dir, name), RetryMedia.GetSegment(i, hevc: false, waiting: false, reorder: true));
            if (i == 0) lines.Add("#EXT-X-DISCONTINUITY");
            lines.Add($"#EXTINF:{RetryMedia.GetDurationTicks90k(i) / 90000d:F6},");
            lines.Add(name);
        }
        File.WriteAllLines(manifestPath, lines);
        File.SetLastWriteTimeUtc(manifestPath, Start.UtcDateTime);

        var timeline = new PlaybackTimeline();
        string playlist = timeline.Render(_dir, First, Start, PlaybackSegmentValidation.CanResume)!;
        string[] uris = Published(playlist);
        Assert.Equal(4, uris.Length);
        Assert.All(uris, uri => Assert.DoesNotContain("clock-", uri));
        Assert.Single(playlist.Split('\n'), line => line == "#EXT-X-DISCONTINUITY");
    }
}
