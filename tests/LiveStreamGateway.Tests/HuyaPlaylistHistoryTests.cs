using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LiveStreamGateway;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace LiveStreamGateway.Tests;

public class HuyaPlaylistHistoryTests
{
    private sealed record Entry(long Number, string Uri, string ProgramTime, decimal Duration, bool Boundary);

    private static string Window(long number, string edge, int target, params (int Second, int Duration)[] slots)
    {
        var lines = new List<string> { "#EXTM3U", "#EXT-X-VERSION:3", $"#EXT-X-TARGETDURATION:{target}",
            $"#EXT-X-MEDIA-SEQUENCE:{number}" };
        foreach (var (second, duration) in slots)
        {
            lines.Add($"#EXT-X-PROGRAM-DATE-TIME:2026-11-30T22:29:{second:D2}+08:00");
            lines.Add($"#EXTINF:{duration},");
            lines.Add($"https://{edge}.example.invalid/part-{second}.ts?signature={edge}-{second}");
        }
        return string.Join('\n', lines);
    }

    private static List<Entry> Entries(string text)
    {
        var entries = new List<Entry>();
        long number = -1;
        string programTime = "";
        decimal duration = 0;
        bool boundary = false;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:")) number = long.Parse(line.Split(':')[1], CultureInfo.InvariantCulture);
            else if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:")) programTime = line["#EXT-X-PROGRAM-DATE-TIME:".Length..];
            else if (line.StartsWith("#EXTINF:")) duration = decimal.Parse(line.Split(':')[1].Split(',')[0], CultureInfo.InvariantCulture);
            else if (line == "#EXT-X-DISCONTINUITY") boundary = true;
            else if (line.StartsWith("https://"))
            {
                entries.Add(new(number++, line, programTime, duration, boundary));
                programTime = "";
                duration = 0;
                boundary = false;
            }
        }
        return entries;
    }

    private sealed class Channel : HttpMessageHandler
    {
        private readonly string id = "huya-history-test-" + Guid.NewGuid().ToString("N");
        private readonly DefaultHttpContext ctx = new() { RequestAborted = TestContext.Current.CancellationToken };
        private readonly HttpClient client;
        private string raw = "";
        public HttpStatusCode UpstreamStatus { get; set; } = HttpStatusCode.OK;
        public int UpstreamRequests { get; private set; }

        public Channel()
        {
            var extractor = new HuyaExtractor(null);
            Assert.True(extractor.InstallCandidates(new JsonArray(new JsonObject
            {
                ["sCdnType"] = "TX", ["sHlsUrl"] = "https://tx.huya.com/live",
                ["sStreamName"] = "test", ["sHlsAntiCode"] = "fm=dGVzdF8w&ctype=test&fs=1"
            }), "OD"));
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            Globals.Extractors[id] = extractor;
            client = new HttpClient(this, disposeHandler: false);
        }

        public void Seed(M3u8CacheEntry entry) => Globals.M3u8Cache[id] = entry;

        public async Task<string> Read(string body, int? previousAgeSeconds = 2)
        {
            raw = body;
            if (previousAgeSeconds is int age && Globals.M3u8Cache.TryGetValue(id, out var cache))
                cache.FetchedAt = DateTime.UtcNow.AddSeconds(-age);
            var result = await HuyaPlaylistEndpoint.HandleAsync(id, ctx, client);
            return Assert.IsType<ContentHttpResult>(result).ResponseContent!;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            UpstreamRequests++;
            return Task.FromResult(new HttpResponseMessage(UpstreamStatus) { RequestMessage = request, Content = new StringContent(raw) });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                client.Dispose();
                Globals.Extractors.TryRemove(id, out _);
                Globals.M3u8Cache.TryRemove(id, out _);
                if (Globals.HuyaRefreshLocks.TryRemove(id, out var gate)) gate.Dispose();
                var directory = Path.Combine(Globals.HLS_FULL_PATH, id);
                if (Directory.Exists(directory))
                {
                    File.Delete(Path.Combine(directory, "lifecycle.log"));
                    Directory.Delete(directory);
                }
            }
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task InFlightReaderKeepsItsOriginalSignedSegmentsAndConsumesEachNewNumberOnce()
    {
        using var channel = new Channel();
        var initial = Entries(await channel.Read(Window(9000, "edge-a", 4, (30, 4), (34, 3), (37, 3))));
        var switched = await channel.Read(Window(100, "edge-b", 3, (37, 3), (40, 3), (43, 3)));
        var entries = Entries(switched);
        Assert.Equal(initial, entries.Take(initial.Count).ToList());
        Assert.Equal([9000L, 9001, 9002, 9003, 9004], entries.Select(x => x.Number));
        Assert.Equal([false, false, false, true, false], entries.Select(x => x.Boundary));
        Assert.Equal(["https://edge-b.example.invalid/part-40.ts?signature=edge-b-40",
            "https://edge-b.example.invalid/part-43.ts?signature=edge-b-43"], entries.Skip(3).Select(x => x.Uri));
        Assert.Contains("#EXT-X-TARGETDURATION:4", switched);
        // A reader holding the first playlist may next need 9001. A reader that already
        // consumed 9002 goes directly to 9003 with no alternate copy of the overlap.
        Assert.Equal(initial[1].Uri, entries.Single(x => x.Number == 9001).Uri);
        Assert.DoesNotContain("edge-b.example.invalid/part-37", switched);
        var refreshed = Entries(await channel.Read(Window(101, "edge-b", 3, (40, 3), (43, 3), (46, 3))));
        Assert.Equal(initial[2], refreshed.Single(x => x.Number == 9002));
        Assert.Equal(entries.Single(x => x.Number == 9003), refreshed.Single(x => x.Number == 9003));
        Assert.Equal([9005L], refreshed.Where(x => x.Number > 9004).Select(x => x.Number));
        Assert.Equal(refreshed.Count, refreshed.Select(x => x.ProgramTime).Distinct().Count());
    }

    [Fact]
    public async Task ExpiredOriginalWindowIsNotAdvertisedAfterRenumbering()
    {
        using var channel = new Channel();
        await channel.Read(Window(9000, "edge-a", 3, (31, 3), (34, 3), (37, 3)));
        var switched = Entries(await channel.Read(Window(100, "edge-b", 3, (37, 3), (40, 3)), previousAgeSeconds: 7));
        var fresh = Assert.Single(switched);
        Assert.Equal(9003, fresh.Number);
        Assert.True(fresh.Boundary);
        Assert.Contains("edge-b.example.invalid/part-40", fresh.Uri);
    }

    [Fact]
    public async Task RecentHistoryHasSixSlotsAndCannotFillARealSequenceGap()
    {
        using var channel = new Channel();
        var old = Entries(await channel.Read(Window(9000, "edge-a", 2,
            (2, 2), (4, 2), (6, 2), (8, 2), (10, 2), (12, 2), (14, 2), (16, 2))));
        var switched = Entries(await channel.Read(Window(100, "edge-b", 2, (16, 2), (18, 2))));
        Assert.Equal(old.TakeLast(6).ToList(), switched.Take(6).ToList());
        Assert.Equal(7, switched.Count);
        Assert.Equal(9008, switched[^1].Number);
        // On the same new edge, 102..104 were never seen. A prefix with contiguous
        // public numbering would relabel old media as those missing segments.
        var afterLoss = Entries(await channel.Read(Window(105, "edge-b", 2, (26, 2), (28, 2))));
        Assert.Equal([9012L, 9013], afterLoss.Select(x => x.Number));
        Assert.All(afterLoss, x => Assert.Contains("edge-b.example.invalid", x.Uri));
    }

    [Fact]
    public async Task RetentionStopsAtAnExplicitlyExpiredSegmentSignature()
    {
        using var channel = new Channel();
        string old = Window(9000, "edge-a", 3, (31, 3), (34, 3), (37, 3))
            .Replace("signature=edge-a-34", "wsSecret=test&wsTime=00000001");
        await channel.Read(old);
        var switched = Entries(await channel.Read(Window(100, "edge-b", 3, (37, 3), (40, 3))));
        Assert.Equal([9002L, 9003], switched.Select(x => x.Number));
        Assert.Contains("edge-a.example.invalid/part-37", switched[0].Uri);
        Assert.Contains("edge-b.example.invalid/part-40", switched[1].Uri);
    }

    [Fact]
    public void ARefreshDoesNotRestartTheClockForPreviouslyRetainedUrls()
    {
        var start = new DateTime(2026, 11, 30, 14, 29, 0, DateTimeKind.Utc);
        var old = new M3u8CacheEntry { FetchedAt = start, Content = Window(70, "edge-a", 3, (10, 3), (13, 3)) };
        var atSwitch = start.AddSeconds(4);
        string joined = HuyaPlaylistHistory.Apply(old, true, Window(72, "edge-b", 3, (16, 3)), atSwitch,
            out var history, out var before);
        Assert.Equal(2, before);
        var cache = new M3u8CacheEntry { FetchedAt = atSwitch, HuyaHistory = history, Content = joined };
        string refreshed = HuyaPlaylistHistory.Apply(cache, false, Window(73, "edge-b", 3, (19, 3)), start.AddSeconds(7),
            out _, out var after);
        Assert.Equal(1, after); // Only the current edge's 72 was independently seen less than six seconds ago.
        Assert.Equal([72L, 73], Entries(refreshed).Select(x => x.Number));
        Assert.DoesNotContain("edge-a.example.invalid", refreshed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedResponsesAlsoTrimExpiredPrefixes(bool upstreamUnavailable)
    {
        using var channel = new Channel { UpstreamStatus = HttpStatusCode.ServiceUnavailable };
        var now = DateTime.UtcNow;
        var oldAt = now.AddSeconds(-6.4);
        var joinedAt = now.AddSeconds(upstreamUnavailable ? -3 : -0.7);
        var old = new M3u8CacheEntry { FetchedAt = oldAt, Content = Window(70, "edge-a", 3, (10, 3), (13, 3)) };
        string fresh = Window(72, "edge-b", 3, (16, 3));
        string joined = HuyaPlaylistHistory.Apply(old, true, fresh, joinedAt, out var history, out var retained);
        Assert.Equal(2, retained);
        channel.Seed(new() { FetchedAt = joinedAt, Content = joined, HuyaHistory = history });
        string served = await channel.Read("", previousAgeSeconds: null);
        Assert.Equal(Entries(fresh), Entries(served));
        Assert.Equal(upstreamUnavailable ? 1 : 0, channel.UpstreamRequests);
    }
}
