using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

[Collection("StreamManager shutdown globals")]
public sealed class YouTubePlaybackSlateTests
{
    [Theory]
    [InlineData("YouTube", true)]
    [InlineData("huya", true)]
    [InlineData("bilibili", false)]
    [InlineData("douyu", false)]
    public void OfflineManifestUsesThePlatformsAvcWaitingSlate(string platform, bool reordered)
    {
        var channel = new ChannelConfig { Id = "yt-slate-test-" + Guid.NewGuid().ToString("N"), Platform = platform };
        var previous = Globals.StreamManager;
        lock (Globals.ConfigLock) Globals.Config.Channels.Add(channel);
        try
        {
            using var service = new StreamManagerService();
            var playlist = Assert.IsType<string>(service.ReadPlaybackManifest(channel.Id, confirmedOffline: true));
            var segment = playlist.Split('\n').First(line => line.EndsWith(".ts", StringComparison.Ordinal));
            Assert.True(service.TryGetPublishedSegment(channel.Id, segment, out var sourceName, out _));
            Assert.StartsWith("waiting-", sourceName);
            Assert.Equal(reordered, sourceName.StartsWith("waiting-reorder-", StringComparison.Ordinal));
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
