using System.Collections.Concurrent;
using LiveStreamGateway;

public partial class StreamManagerService
{
    private readonly ConcurrentDictionary<string, YouTubeSourceCache> _youtubeSources = new(StringComparer.Ordinal);
    private readonly Func<ChannelConfig, CancellationToken, Task<YouTubeLiveSource>> _resolveYouTube;

    internal void ResetYouTubeSource(string channelId) => _youtubeSources.TryRemove(channelId, out _);

    internal (bool Active, string? Reason) GetYouTubePerformance(string channelId)
    {
        var reason = _youtubeSources.TryGetValue(channelId, out var source) ? source.FallbackMessage : null;
        return (reason != null, reason);
    }

    private async Task<YouTubeLiveSource> OpenYouTubeSourceAsync(ChannelConfig channel, CancellationToken token)
    {
        string fingerprint = SourceFingerprint(channel);
        var cache = _youtubeSources.AddOrUpdate(channel.Id, _ => new(fingerprint),
            (_, old) => old.Fingerprint == fingerprint ? old : new(fingerprint));
        var available = await cache.OpenAsync(DateTime.UtcNow,
            () => _resolveYouTube(channel, token),
            (source, reused) => YouTubeLiveInput.PrepareAsync(source, token, reusingSource: reused), token);
        if (cache.TakeChange() is { } step)
            LogHuyaEvent(channel.Id, "youtube-performance-fallback", $"from={step.From} to={available.Quality} reason={step.Reason}");
        return available;
    }

    private bool MeasureYouTubeThroughput(ChannelConfig channel, StreamingSession session)
    {
        if (_startupLocks.TryGetValue(channel.Id, out var gate) && gate.Wait(0))
        {
            try
            {
                if (_youtubeSources.TryGetValue(channel.Id, out var source)) source.ReleaseExpired(DateTime.UtcNow);
            }
            finally { gate.Release(); }
        }
        if (session.YouTubePerformance == null) return false;
        var directory = Path.Combine(Globals.HLS_FULL_PATH, channel.Id);
        var published = PlaybackTimeline.ReadPublishedDurations(directory, session.SessionId);
        return session.YouTubePerformance.Observe(DateTime.UtcNow, published);
    }

    // Called after a recovery actually receives its channel budget, under the startup lock.
    private void PrepareYouTubeRecovery(ChannelConfig channel, StreamingSession session, string reason,
        MediaFaultSignal? signal, DateTime now)
    {
        if (!_youtubeSources.TryGetValue(channel.Id, out var source)) return;
        if (session.YouTubeSourceExpired ||
            (session.ReusedYouTubeSource && (reason is "ffmpeg-exited" or "startup-timeout" or "manifest-stale") &&
                (!session.PublishedYouTubeMedia || now - session.CreatedAtUtc <= TimeSpan.FromSeconds(90))))
        {
            source.InvalidateUrls(now);
            return;
        }
        source.RecordRecovery(now, signal?.Category ?? reason);
    }
}
