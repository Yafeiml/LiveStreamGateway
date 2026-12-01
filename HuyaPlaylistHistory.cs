using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;

namespace LiveStreamGateway;

// Keep the published overlap available to the running HLS demuxer while it
// finishes reading older segments. This history never participates in raw CDN
// window alignment and is discarded with the accepted session cache.
internal sealed class HuyaPlaylistHistory(DateTime rebasedAt, Dictionary<long, DateTime> retainedAt)
{
    private const int MaxRetained = 6;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(Globals.HUYA_STALE_CACHE_MAX_SECONDS);
    private readonly DateTime _rebasedAt = rebasedAt;
    private readonly Dictionary<long, DateTime> _retainedAt = retainedAt;

    internal static string Apply(M3u8CacheEntry cached, bool rebased, string fresh, DateTime now,
        out HuyaPlaylistHistory? history, out int retained)
    {
        history = null;
        retained = 0;
        var oldHistory = cached.HuyaHistory;
        if (!rebased && (oldHistory == null || !Recent(oldHistory._rebasedAt, now))) return fresh;
        if (!Recent(cached.FetchedAt, now)) return fresh;
        var old = Parse(cached.Content);
        var current = Parse(fresh);
        if (old == null || current == null || current.Head <= old.Head) return fresh;
        if (current.Header.Contains("#EXT-X-INDEPENDENT-SEGMENTS") && !old.Header.Contains("#EXT-X-INDEPENDENT-SEGMENTS"))
            return fresh; // The new global tag cannot vouch for older decoder boundaries.
        long distance = current.Head - old.Head;
        // Every retained sequence must already have been published. Never fill
        // a real missing sequence, even if a still older URL happens to work.
        if (distance > old.Parts.Count) return fresh;
        int end = (int)distance;
        var ages = new Dictionary<long, DateTime>();
        int target = current.Target;
        for (int i = end - 1; i >= 0 && retained < MaxRetained; i--)
        {
            long sequence = old.Head + i;
            DateTime lastSeen;
            if (oldHistory != null && oldHistory._retainedAt.TryGetValue(sequence, out lastSeen))
            {
                if (!Recent(oldHistory._rebasedAt, now)) break;
            }
            else lastSeen = cached.FetchedAt;
            var part = old.Parts[i];
            if (!Recent(lastSeen, now) || SignatureExpired(part.Uri, now)) break;
            ages.Add(sequence, lastSeen);
            target = Math.Max(target, (int)Math.Ceiling(part.Duration));
            retained++;
        }
        if (retained == 0) return fresh;

        history = new(rebased ? now : oldHistory!._rebasedAt, ages);
        var parts = old.Parts.GetRange(end - retained, retained).Concat(current.Parts);
        return Render(current, current.Head - retained, target, parts);
    }

    internal static string CachedContent(M3u8CacheEntry cached, DateTime now)
    {
        var state = cached.HuyaHistory;
        if (state == null) return cached.Content;
        var parsed = Parse(cached.Content);
        if (parsed == null) return cached.Content; // Only successfully parsed windows receive history.
        int trim = Recent(state._rebasedAt, now) ? 0 : state._retainedAt.Count;
        for (int i = trim; i < state._retainedAt.Count; i++)
        {
            if (!Recent(state._retainedAt[parsed.Head + i], now) || SignatureExpired(parsed.Parts[i].Uri, now))
                trim = i + 1;
        }
        return trim == 0 ? cached.Content : Render(parsed, parsed.Head + trim, parsed.Target, parsed.Parts.Skip(trim));
    }

    private static string Render(Parsed current, long head, int target, IEnumerable<Part> parts)
    {
        var lines = new List<string>();
        foreach (string line in current.Header)
        {
            if (line.StartsWith(SequenceTag, StringComparison.Ordinal)) lines.Add(SequenceTag + head.ToString(CultureInfo.InvariantCulture));
            else if (line.StartsWith(TargetTag, StringComparison.Ordinal)) lines.Add(TargetTag + target.ToString(CultureInfo.InvariantCulture));
            else lines.Add(line);
        }
        foreach (var part in parts) lines.AddRange(part.Lines);
        return string.Join('\n', lines) + "\n";
    }

    private static bool Recent(DateTime seen, DateTime now) => seen <= now && now - seen <= Lifetime;

    private static bool SignatureExpired(Uri uri, DateTime now)
    {
        // Only inspect an explicit deadline on this exact segment, never infer
        // a deadline from the master URL, a new edge or an opaque signature.
        var query = QueryHelpers.ParseQuery(uri.Query);
        bool Expired(string secret, string key) =>
            query.ContainsKey(secret) && query.TryGetValue(key, out var values) && values.Count == 1 &&
            values[0] is { Length: 8 } hex && uint.TryParse(hex, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out uint seconds) && seconds <= new DateTimeOffset(now).ToUnixTimeSeconds();
        return Expired("wsSecret", "wsTime") || Expired("txSecret", "txTime");
    }

    private const string SequenceTag = "#EXT-X-MEDIA-SEQUENCE:";
    private const string TargetTag = "#EXT-X-TARGETDURATION:";
    private sealed record Part(string[] Lines, Uri Uri, double Duration);
    private sealed record Parsed(long Head, int Target, string[] Header, List<Part> Parts);

    private static Parsed? Parse(string content)
    {
        var header = new List<string>();
        var pending = new List<string>();
        var parts = new List<Part>();
        long head = -1;
        int target = 0;
        double duration = 0;
        foreach (string raw in content.Split('\n'))
        {
            string line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var number = line.AsSpan(8);
                int comma = number.IndexOf(',');
                if (duration != 0 || !double.TryParse(comma < 0 ? number : number[..comma], NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out duration) || !(duration > 0 && duration <= 3600)) return null;
                pending.Add(line);
            }
            else if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.Ordinal) || line == "#EXT-X-DISCONTINUITY")
                pending.Add(line);
            else if (line[0] != '#')
            {
                if (duration <= 0 || !Uri.TryCreate(line, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                    !uri.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) return null;
                pending.Add(line);
                parts.Add(new(pending.ToArray(), uri, duration));
                pending.Clear();
                duration = 0;
            }
            else
            {
                // Unrecognized tags may carry encryption, byte ranges or init
                // maps. Do not transplant segments whose interpretation depends on them.
                if (pending.Count != 0 || parts.Count != 0) return null;
                if (line.StartsWith(SequenceTag, StringComparison.Ordinal))
                {
                    if (head >= 0 || !long.TryParse(line.AsSpan(SequenceTag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out head)) return null;
                }
                else if (line.StartsWith(TargetTag, StringComparison.Ordinal))
                {
                    if (target != 0 || !int.TryParse(line.AsSpan(TargetTag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out target)) return null;
                }
                else if (line is not ("#EXTM3U" or "#EXT-X-INDEPENDENT-SEGMENTS") &&
                    !line.StartsWith("#EXT-X-VERSION:", StringComparison.Ordinal) && !line.StartsWith("#EXT-X-ALLOW-CACHE:", StringComparison.Ordinal)) return null;
                header.Add(line);
            }
        }
        return head >= 0 && target > 0 && parts.Count > 0 && pending.Count == 0 ? new(head, target, header.ToArray(), parts) : null;
    }
}
