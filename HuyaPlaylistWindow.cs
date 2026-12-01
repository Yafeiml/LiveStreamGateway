using System.Globalization;

namespace LiveStreamGateway;

// Huya edges can assign different media sequence numbers to the same live broadcast.
// Base numbers the first entry in the raw window; Trim omits entries older than our published window.
internal sealed record HuyaPlaylistWindow(long Base, int Trim = 0, long? Boundary = null, bool Rebased = false, bool ConfirmedForward = false)
{
    private const string SequenceTag = "#EXT-X-MEDIA-SEQUENCE:";
    private const string TimeTag = "#EXT-X-PROGRAM-DATE-TIME:";
    internal readonly record struct Segment(DateTimeOffset Start, TimeSpan Duration);
    internal sealed record ForwardCandidate(long Base, Segment[] Tail, DateTime ReceivedAt);

    internal static HuyaPlaylistWindow? Select(M3u8CacheEntry cached, HlsMediaPlaylistSnapshot current, string raw, TimeSpan elapsed)
    {
        try { return Align(cached, current, raw, elapsed); }
        catch (OverflowException) { return null; }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static HuyaPlaylistWindow? Align(M3u8CacheEntry cached, HlsMediaPlaylistSnapshot current, string raw, TimeSpan elapsed)
    {
        var previous = cached.Snapshot!;
        long previousRaw = previous.MediaSequence!.Value, currentRaw = current.MediaSequence!.Value;
        var old = cached.HuyaWindow ?? new(previousRaw);
        long oldEnd = checked(old.Base + (previous.SegmentIdentities.Count - 1));
        long delta = currentRaw - previousRaw;
        bool backwards = delta < 0;
        var mapped = checked(old.Base + delta);
        bool rebase = false, confirmedForward = false;
        // Only look at wall clocks when sequence arithmetic fails. Ordinary lost
        // segments still flow through the existing continuity and failover logic.
        long gap = Math.Max(0, delta - previous.SegmentIdentities.Count);
        if (backwards || gap > 0)
        {
            bool remoteWindow = backwards || gap > Math.Max(32L, (long)previous.SegmentIdentities.Count + current.SegmentIdentities.Count);
            var earlier = TimedSegments(cached.RawContent);
            var later = TimedSegments(raw);
            if (earlier != null && later != null)
            {
                var anchor = FindOverlap(earlier, later);
                if (anchor.HasValue)
                {
                    mapped = checked(old.Base + anchor.Value);
                    rebase = true;
                }
                else
                {
                    // The two edges sometimes divide the overlap differently. Drop the
                    // ambiguous prefix, and resume at the first entirely new timed segment.
                    var lastEnd = earlier.Skip(old.Trim).Max(s => s.Start + s.Duration);
                    int firstNew = later.FindIndex(s => s.Start >= lastEnd);
                    if (remoteWindow && firstNew >= 0 &&
                        (later[firstNew].Start - lastEnd <= TimeSpan.FromSeconds(Globals.HUYA_STALE_CACHE_MAX_SECONDS) ||
                         (firstNew == 0 && CanBridgeForward(later[0].Start - lastEnd, elapsed,
                             cached, earlier, currentRaw, raw, later, out confirmedForward))))
                    {
                        mapped = checked(oldEnd + 1 - firstNew);
                        rebase = true;
                    }
                    else if (remoteWindow || later[0].Start <= earlier[^1].Start) return null;
                }
            }
            else if (remoteWindow) return null;
        }

        long end = checked(mapped + (current.SegmentIdentities.Count - 1));
        long minVisible = checked(old.Base + old.Trim);
        if (mapped < 0 || end < oldEnd || (rebase && end == oldEnd)) return null;
        int trim = checked((int)Math.Max(0, minVisible - mapped));
        // For a numbering change only publish the new tail. Overlapping entries
        // from another cache node may have different URLs or decoder parameters.
        if (rebase) trim = checked((int)Math.Max(trim, Math.Max(0, oldEnd + 1 - mapped)));
        if ((trim > 0 || mapped != currentRaw) && !CanRewrite(raw)) return null;
        long? boundary = rebase ? checked(mapped + trim) : old.Boundary;
        if (boundary < mapped + trim) boundary = null;
        return new(mapped, trim, boundary, rebase, confirmedForward);
    }

    // A slow refresh can span the entire upstream window. Bridge a real gap only
    // when the reported whole-second PDT agrees with the time between the two fetches.
    private static bool CanBridgeForward(TimeSpan gap, TimeSpan elapsed, M3u8CacheEntry cached, List<Segment> previous,
        long sequence, string raw, List<Segment> current, out bool confirmed)
    {
        confirmed = false;
        var limit = TimeSpan.FromSeconds(MediaRecoveryPolicy.FreshOutputSeconds);
        if (elapsed <= TimeSpan.Zero || elapsed > limit || gap > limit ||
            !IsClearTsWindow(cached.RawContent) || !IsClearTsWindow(raw)) return false;
        var receivedAt = cached.FetchedAt + elapsed;
        var candidate = cached.HuyaForwardCandidate;
        bool clocksAgree = (gap - elapsed).Duration() <= TimeSpan.FromSeconds(1);
        if (candidate == null)
        {
            if (clocksAgree) return true;
            // Never let repeated reads of the same rejected fragment pass just because time went by.
            // Keep a bounded timestamp/sequence witness with this accepted cache entry, without URLs.
            RememberCandidate(cached, sequence, current, receivedAt);
            return false;
        }

        if (receivedAt <= candidate.ReceivedAt || !NearLiveEdge(previous[^1], cached.FetchedAt, limit) ||
            !NearLiveEdge(current[^1], receivedAt, limit)) return false;
        bool usableCandidate = (candidate.ReceivedAt - cached.FetchedAt).TotalSeconds <= Globals.HUYA_STALE_CACHE_MAX_SECONDS &&
            NearLiveEdge(candidate.Tail[^1], candidate.ReceivedAt, limit);
        bool sharesNumber = false;
        for (int i = 0; i < candidate.Tail.Length; i++)
        {
            long index = checked(candidate.Base + i) - sequence;
            if (index < 0 || index >= current.Count) continue;
            if (candidate.Tail[i] != current[(int)index]) return false;
            sharesNumber = true;
        }

        var candidateEnd = candidate.Tail.Max(s => s.Start + s.Duration);
        var currentEnd = current.Max(s => s.Start + s.Duration);
        long nextSequence = checked(candidate.Base + candidate.Tail.Length);
        bool laterTail = current[^1].Start > candidate.Tail[^1].Start && currentEnd > candidateEnd;
        bool sameNumbering = sharesNumber && checked(sequence + current.Count) > nextSequence ||
            sequence == nextSequence && current[0].Start == candidateEnd;
        if (usableCandidate && laterTail && sameNumbering)
        {
            confirmed = true;
            return true;
        }

        // A genuinely different window can still qualify on its own. A future-dated
        // unusable first sample must not pin an otherwise valid, disjoint window.
        bool differentWindow = laterTail && (sharesNumber || current[0].Start >= candidateEnd ||
            FindOverlap(candidate.Tail, current).HasValue);
        bool beforeUnusable = !usableCandidate && !sharesNumber && currentEnd <= candidate.Tail[0].Start;
        if (!differentWindow && !beforeUnusable) return false;
        if (clocksAgree) return true;
        if (elapsed.TotalSeconds <= Globals.HUYA_STALE_CACHE_MAX_SECONDS)
            RememberCandidate(cached, sequence, current, receivedAt);
        return false;
    }

    private static void RememberCandidate(M3u8CacheEntry cached, long sequence, List<Segment> current, DateTime receivedAt)
    {
        int skip = Math.Max(0, current.Count - 8);
        cached.HuyaForwardCandidate = new(checked(sequence + skip), current.Skip(skip).ToArray(), receivedAt);
    }

    private static bool NearLiveEdge(Segment last, DateTime receivedAt, TimeSpan limit)
    {
        var age = receivedAt - last.Start.UtcDateTime;
        return age >= TimeSpan.Zero && age <= limit;
    }

    private static bool IsClearTsWindow(string playlist) =>
        CanRewrite(playlist) && Lines(playlist).Where(line => line.Length > 0 && line[0] != '#').All(line =>
        {
            int suffix = line.IndexOfAny(['?', '#']);
            return line.AsSpan(0, suffix < 0 ? line.Length : suffix).EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
        });

    private static int? FindOverlap(IReadOnlyList<Segment> previous, List<Segment> current)
    {
        for (int i = 0; i < previous.Count; i++)
        for (int j = 0; j < current.Count; j++)
        {
            if (previous[i] != current[j]) continue;
            int shift = i - j;
            bool consistent = true;
            for (int k = Math.Max(0, -shift); k < current.Count && k + shift < previous.Count; k++)
                if (previous[k + shift] != current[k]) { consistent = false; break; }
            if (consistent) return shift;
        }
        return null;
    }

    // Restrict cuts to the clear, self-contained TS playlists Huya serves. With
    // implicit AES IVs, byte ranges or init maps, changing the sequence can change the media.
    private static bool CanRewrite(string playlist) => Lines(playlist).All(line =>
        !line.StartsWith("#EXT", StringComparison.Ordinal) || line is "#EXTM3U" or "#EXT-X-ENDLIST" or "#EXT-X-INDEPENDENT-SEGMENTS" ||
        line.StartsWith(SequenceTag) || line.StartsWith(TimeTag) || line.StartsWith("#EXTINF:") ||
        line.StartsWith("#EXT-X-TARGETDURATION:") || line.StartsWith("#EXT-X-VERSION:") || line.StartsWith("#EXT-X-ALLOW-CACHE:"));

    private static List<Segment>? TimedSegments(string playlist)
    {
        var segments = new List<Segment>();
        DateTimeOffset? time = null;
        TimeSpan duration = default;
        foreach (string line in Lines(playlist))
        {
            if (line.StartsWith(TimeTag))
            {
                if (!DateTimeOffset.TryParse(line.AsSpan(TimeTag.Length), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var stamp)) return null;
                time = stamp;
            }
            else if (line.StartsWith("#EXTINF:"))
            {
                var value = line.AsSpan(8);
                int comma = value.IndexOf(',');
                if (!double.TryParse(comma < 0 ? value : value[..comma], NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out double seconds) || !(seconds > 0 && seconds <= 3600)) return null;
                duration = TimeSpan.FromSeconds(seconds);
            }
            else if (line.Length > 0 && line[0] != '#')
            {
                if (time == null || duration == default || (segments.Count > 0 && time <= segments[^1].Start)) return null;
                segments.Add(new(time.Value, duration));
                time = null;
                duration = default;
            }
        }
        return segments.Count == 0 ? null : segments;
    }

    internal string Apply(string content, long rawBase)
    {
        if (Base == rawBase && Trim == 0 && !Boundary.HasValue) return content;
        var lines = new List<string>();
        int index = 0;
        foreach (string line in Lines(content))
        {
            if (line.StartsWith(SequenceTag))
                lines.Add(SequenceTag + (Base + Trim).ToString(CultureInfo.InvariantCulture));
            else if (line.Length > 0 && line[0] != '#')
            {
                if (index++ >= Trim) lines.Add(line);
            }
            else if (line.StartsWith(TimeTag) || line.StartsWith("#EXTINF:"))
            {
                if (index < Trim) continue;
                if (line.StartsWith("#EXTINF:") && Boundary == Base + index) lines.Add("#EXT-X-DISCONTINUITY");
                lines.Add(line);
            }
            else lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    private static IEnumerable<string> Lines(string text) =>
        text.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim().TrimStart('\uFEFF'));
}
