using System.Collections.Concurrent;
using LiveStreamGateway;

public partial class StreamManagerService
{
    private sealed record FinishedPlayback(PlaybackTimeline Timeline, DateTimeOffset Until);

    private sealed class ChannelPlayback(string checkpointPath)
    {
        internal PlaybackTimeline Current = new(checkpointPath: checkpointPath);
        internal readonly List<FinishedPlayback> Finished = [];
        internal void Prune(DateTimeOffset now) => Finished.RemoveAll(p => p.Until <= now);
    }

    private readonly ConcurrentDictionary<string, ChannelPlayback> _playback = new(StringComparer.Ordinal);

    private static string TimelineCheckpointPath(string channelId) =>
        Path.Combine(Globals.HLS_FULL_PATH, channelId, "timeline-clock.json");

    internal string? ReadPlaybackManifest(string channelId, bool confirmedOffline = false, bool sourceError = false,
        bool waking = false, bool verifyOpening = false)
    {
        var config = GetEnabledChannel(channelId);
        // Jellyfin probes the AVC waiting slate before it sees the live stream's reordered frames.
        bool useReorderedAvcSlate = string.Equals(config?.Platform, "huya", StringComparison.OrdinalIgnoreCase)
            || string.Equals(config?.Platform, "youtube", StringComparison.OrdinalIgnoreCase);
        var channel = _playback.GetOrAdd(channelId, id => new(TimelineCheckpointPath(id)));
        lock (channel)
        {
            var now = DateTimeOffset.UtcNow;
            channel.Prune(now);
            var sessionId = _sessions.TryGetValue(channelId, out var session) && !SessionHasExited(session)
                ? session.SessionId : null;
            string directory = Path.Combine(Globals.HLS_FULL_PATH, channelId);
            if (!channel.Current.HasRecentViewer(now)) session?.Compatibility.Release();
            return channel.Current.Render(directory, sessionId, now, PlaybackSegmentValidation.CanResume,
                confirmedOffline: confirmedOffline, sourceError: sourceError,
                useReorderedAvcSlate: useReorderedAvcSlate, waking: waking, verifyOpening: verifyOpening,
                selectCompatibleSession: (input, target, shortenGops) => session?.Compatibility.Select(FFMPEG_EXE_PATH,
                    directory, session.SessionId, input, target, shortenGops, now, details => LogLifecycle(channelId, "waiting-codec", details)));
        }
    }

    private bool HasPlaybackWindow(string channelId)
    {
        if (!_playback.TryGetValue(channelId, out var channel)) return false;
        lock (channel) return channel.Current.HasStarted;
    }

    private void ResetSleepingPlayback(string channelId)
    {
        var channel = _playback.GetOrAdd(channelId, id => new(TimelineCheckpointPath(id)));
        lock (channel)
        {
            channel.Current.Finish(DateTimeOffset.UtcNow);
            channel.Current = new(channel.Current.LastLiveCodec, TimelineCheckpointPath(channelId));
            channel.Finished.Clear();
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
            if (channel.Current.Finish(now) != null)
                channel.Finished.Add(new(channel.Current, now.AddSeconds(Globals.HLS_SEGMENT_RETENTION_SECONDS)));
            channel.Current = new(channel.Current.LastLiveCodec, TimelineCheckpointPath(channelId));
        }
    }

    private string? ReadEndedPlayback(string channelId)
    {
        if (!_playback.TryGetValue(channelId, out var channel)) return null;
        lock (channel)
        {
            EndPlayback(channelId);
            var now = DateTimeOffset.UtcNow;
            channel.Prune(now);
            return channel.Finished.LastOrDefault()?.Timeline.Finish(now);
        }
    }

    private void ReleaseIdleCompatibility(string channelId, StreamingSession session)
    {
        if (!_playback.TryGetValue(channelId, out var channel)) return;
        lock (channel)
            if (!channel.Current.HasRecentViewer(DateTimeOffset.UtcNow))
                session.Compatibility.Release();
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

    private void FlushPlaybackCheckpoints()
    {
        foreach (var channel in _playback.Values)
        {
            lock (channel) channel.Current.FlushCheckpoint();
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
