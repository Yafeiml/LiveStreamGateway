using System.Collections.Concurrent;
using LiveStreamGateway;

public partial class StreamManagerService
{
    private sealed record FinishedPlayback(PlaybackTimeline Timeline, string Playlist, DateTimeOffset Until);

    private sealed class ChannelPlayback
    {
        internal PlaybackTimeline Current = new();
        internal readonly List<FinishedPlayback> Finished = [];
        internal void Prune(DateTimeOffset now) => Finished.RemoveAll(p => p.Until <= now);
    }

    private readonly ConcurrentDictionary<string, ChannelPlayback> _playback = new(StringComparer.Ordinal);

    internal string? ReadPlaybackManifest(string channelId)
    {
        var channel = _playback.GetOrAdd(channelId, _ => new());
        lock (channel)
        {
            var now = DateTimeOffset.UtcNow;
            channel.Prune(now);
            var sessionId = _sessions.TryGetValue(channelId, out var session) && !SessionHasExited(session)
                ? session.SessionId : null;
            var playlist = channel.Current.Render(Path.Combine(Globals.HLS_FULL_PATH, channelId), sessionId,
                now, PlaybackSegmentValidation.CanResume);
            if (playlist != null) return playlist;
            return sessionId == null && Globals.GetState(channelId) == ChannelState.Offline
                ? channel.Finished.LastOrDefault()?.Playlist : null;
        }
    }

    private void EndPlayback(string channelId)
    {
        if (!_playback.TryGetValue(channelId, out var channel)) return;
        lock (channel)
        {
            var now = DateTimeOffset.UtcNow;
            channel.Prune(now);
            if (!channel.Current.HasStarted) return;
            if (channel.Current.Finish(now) is { } playlist)
                channel.Finished.Add(new(channel.Current, playlist, now.AddSeconds(Globals.HLS_SEGMENT_RETENTION_SECONDS)));
            channel.Current = new();
        }
    }

    private bool HasRecentPlaybackViewer(string channelId)
    {
        if (!_playback.TryGetValue(channelId, out var channel)) return false;
        lock (channel) return channel.Current.HasRecentViewer(DateTimeOffset.UtcNow);
    }

    internal bool TryGetPublishedSegment(string channelId, string publicName, out string sourceName, out long offset)
    {
        sourceName = string.Empty;
        offset = 0;
        if (!_playback.TryGetValue(channelId, out var channel)) return false;
        lock (channel)
        {
            var now = DateTimeOffset.UtcNow;
            channel.Prune(now);
            if (channel.Current.TryGetSegment(publicName, now, out sourceName, out offset)) return true;
            foreach (var finished in channel.Finished)
                if (finished.Timeline.TryGetSegment(publicName, now, out sourceName, out offset)) return true;
            return false;
        }
    }

    private HashSet<string> GetRetainedPlaybackFiles(string channelId)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_playback.TryGetValue(channelId, out var channel)) return files;
        lock (channel)
        {
            var now = DateTimeOffset.UtcNow;
            channel.Prune(now);
            files.UnionWith(channel.Current.GetRetainedSourceFiles(now));
            foreach (var item in channel.Finished) files.UnionWith(item.Timeline.GetRetainedSourceFiles(now));
        }
        return files;
    }
}
