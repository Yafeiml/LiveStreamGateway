namespace LiveStreamGateway;

/// <summary>Counts actual EXTINF media seconds once per published sequence of this FFmpeg session.</summary>
internal sealed class YouTubePerformanceGuard
{
    private readonly Queue<(DateTime Time, double Media)> _samples = new();
    private long _lastSequence = -1;
    private DateTime _first, _last;
    private double _media;

    internal bool Observe(DateTime now, IReadOnlyList<(long Sequence, double Duration)> segments)
    {
        if (segments.Count == 0) return false;
        // A long polling gap can hide published segments outside the sliding manifest.
        // Discard that interval instead of treating missing samples as slow encoding.
        if (_lastSequence < 0 || now < _last || segments[0].Sequence > _lastSequence + 1 ||
            segments[^1].Sequence < _lastSequence || now - _last > TimeSpan.FromSeconds(60))
        {
            _first = _last = now;
            _lastSequence = segments[^1].Sequence;
            _media = 0;
            _samples.Clear();
            return false;
        }
        foreach (var segment in segments)
        {
            if (segment.Sequence <= _lastSequence) continue;
            _lastSequence = segment.Sequence;
            _media += segment.Duration;
        }
        if (now - _first < TimeSpan.FromSeconds(30) || now - _last < TimeSpan.FromSeconds(1)) return false;
        _last = now;
        _samples.Enqueue((now, _media));
        var cutoff = now.AddSeconds(-60);
        while (_samples.Count > 1 && _samples.ElementAt(1).Time <= cutoff) _samples.Dequeue();
        var baseline = _samples.Peek();
        double seconds = (now - baseline.Time).TotalSeconds;
        return seconds >= 60 && _media - baseline.Media < 0.85 * seconds;
    }
}
