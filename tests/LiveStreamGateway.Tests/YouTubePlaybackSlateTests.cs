using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

[Collection("StreamManager shutdown globals")]
public sealed class YouTubePlaybackSlateTests
{
    [Theory]
    [InlineData("YouTube", true, false)]
    [InlineData("huya", true, false)]
    [InlineData("bilibili", false, false)]
    [InlineData("douyu", false, false)]
    [InlineData("YouTube", true, true)]
    [InlineData("huya", true, true)]
    [InlineData("bilibili", false, true)]
    [InlineData("douyu", false, true)]
    public void OpeningManifestUsesThePlatformsAvcSlate(string platform, bool reordered, bool waking)
    {
        var channel = new ChannelConfig { Id = "yt-slate-test-" + Guid.NewGuid().ToString("N"), Platform = platform };
        var previous = Globals.StreamManager;
        lock (Globals.ConfigLock) Globals.Config.Channels.Add(channel);
        try
        {
            using var service = new StreamManagerService();
            var playlist = Assert.IsType<string>(service.ReadPlaybackManifest(channel.Id, confirmedOffline: !waking, waking: waking));
            var segment = playlist.Split('\n').First(line => line.EndsWith(".ts", StringComparison.Ordinal));
            Assert.True(service.TryGetPublishedSegment(channel.Id, segment, out var sourceName, out _));
            string prefix = waking ? "waking-" : "waiting-";
            Assert.StartsWith(prefix, sourceName);
            Assert.Equal(reordered, sourceName.StartsWith(prefix + "reorder-", StringComparison.Ordinal));
        }
        finally
        {
            lock (Globals.ConfigLock) Globals.Config.Channels.Remove(channel);
            Globals.StreamManager = previous;
            var directory = Path.Combine(Globals.HLS_FULL_PATH, channel.Id);
            if (Directory.Exists(directory))
            {
                File.Delete(Path.Combine(directory, "timeline-clock.json"));
                Directory.Delete(directory);
            }
        }
    }
}
