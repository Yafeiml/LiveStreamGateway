using System.Collections.Concurrent;

namespace LiveStreamGateway;

// All probes for one channel run under its startup gate. Use the same deadline for
// background discovery and player requests so a waiting player cannot bypass backoff.
internal sealed class ChannelProbeSchedule
{
    private sealed record Entry(DateTime NextUtc, int Failures, bool AccessFailure);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    internal bool IsWaiting(string id, DateTime now) =>
        _entries.TryGetValue(id, out var entry) && entry.NextUtc > now;

    internal void Reset(string id) => _entries.TryRemove(id, out _);

    internal void ClearFailures(string id)
    {
        if (_entries.TryGetValue(id, out var entry) && entry.Failures != 0)
            _entries.TryUpdate(id, entry with { Failures = 0, AccessFailure = false }, entry);
    }

    internal void Record(ChannelConfig channel, ChannelState state, DateTime now, bool accessFailure = false)
    {
        if (!string.Equals(channel.Platform, "youtube", StringComparison.OrdinalIgnoreCase))
        {
            var interval = state == ChannelState.Ended ? TimeSpan.FromHours(6) : TimeSpan.FromSeconds(30);
            _entries[channel.Id] = new(now + interval, 0, false);
            return;
        }

        int failures = 0;
        int seconds = 30;
        switch (state)
        {
            case ChannelState.Error:
                _entries.TryGetValue(channel.Id, out var previous);
                failures = previous?.AccessFailure == accessFailure ? Math.Min(previous.Failures + 1, 3) : 1;
                seconds = accessFailure
                    ? failures switch { 1 => 300, 2 => 900, _ => 1800 }
                    : failures switch { 1 => 60, 2 => 120, _ => 300 };
                break;
            case ChannelState.Offline:
                seconds = Random.Shared.Next(120, 181);
                break;
            case ChannelState.Ended:
                seconds = 6 * 60 * 60;
                break;
            case ChannelState.Starting:
                // A new FFmpeg process is not yet evidence that media is being published.
                if (_entries.TryGetValue(channel.Id, out var starting))
                {
                    failures = starting.Failures;
                    accessFailure = starting.AccessFailure;
                }
                break;
        }
        _entries[channel.Id] = new(now.AddSeconds(seconds), failures, accessFailure);
    }
}
