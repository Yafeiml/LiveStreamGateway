using System.Globalization;
using System.Text;
using LiveStreamGateway;

/// <summary>The playlist seen by viewers. The recovery manager continues to read FFmpeg's own playlist.</summary>
internal sealed class PlaybackTimeline
{
    private const int WindowSegments = 15;
    private const int MinimumTargetSeconds = 8;
    private const long ClockWrap = 1L << 33;
    private const long ClockMask = ClockWrap - 1;
    private static readonly TimeSpan ViewerTimeout = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private readonly List<Segment> _window = [];
    private readonly Dictionary<string, Retained> _retained = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _recoveryChecks = new(StringComparer.Ordinal);
    private long _firstSequence, _removedDiscontinuities, _lastRealSequence = -1, _lastSlot = -1;
    private string? _realSession;
    private DateTimeOffset _lastRequest, _lastRealAdvance, _nextRetryAt, _endTime;
    private int _targetDuration;
    private long? _nextClock;
    private long _realOffset;
    private PlaybackVideoCodec _videoCodec;
    private int _codecReadAttempts;
    private TimeSpan _stallGrace = TimeSpan.FromSeconds(10);
    private bool _retrying, _finished;

    private sealed record Segment(string File, double Duration, bool Discontinuity, DateTimeOffset ProgramTime, bool IsRetry, long Offset)
    {
        public string PublicFile { get; } = Offset == 0 ? File : FormattableString.Invariant($"clock-{Offset}-{File}");
    }
    private sealed record Retained(Segment Segment, DateTimeOffset Until);
    private sealed record SourceSegment(long Sequence, string File, double Duration, bool Discontinuity, DateTimeOffset? ProgramTime);
    private sealed record Source(IReadOnlyList<SourceSegment> Segments, int TargetDuration, DateTimeOffset Written);

    internal bool HasStarted { get { lock (_gate) return _window.Count != 0; } }

    internal bool HasRecentViewer(DateTimeOffset now)
    {
        lock (_gate) return !_finished && _window.Count > 0 && now - _lastRequest < ViewerTimeout;
    }

    internal string? Render(string channelDirectory, string? sourceSessionId, DateTimeOffset now, Func<string, bool> isDecodable,
        Func<string, PlaybackVideoCodec>? getCodec = null, Func<string, long?>? readVideoClock = null)
    {
        lock (_gate)
        {
            if (_finished) return null;
            // An older request can carry the previous process ID after a newer request recovered.
            if (now < _lastRequest) return _window.Count == 0 ? null : Playlist();
            PruneRetained(now);
            if (_window.Count > 0 && now - _lastRequest >= ViewerTimeout) ResetIdle(now);

            var source = ReadSource(channelDirectory, sourceSessionId);
            if (source != null && now - source.Written <= Grace(source.TargetDuration))
                AppendReal(source, sourceSessionId!, channelDirectory, isDecodable, getCodec ?? PlaybackSegmentValidation.GetVideoCodec,
                    readVideoClock ?? ReadClock, now);
            if (_window.Count == 0) return null; // First tune-in needs a real, live channel.

            bool replaced = _realSession != sourceSessionId;
            if (!_retrying && CanInsertRetry && (replaced || now - _lastRealAdvance >= _stallGrace))
            {
                _retrying = true;
                _nextRetryAt = now;
            }
            if (_retrying) AppendRetryUntil(now);
            _lastRequest = now;
            return Playlist();
        }
    }

    internal string? Finish(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_finished)
            {
                if (_window.Count > 0 && now - _lastRequest >= ViewerTimeout) ResetIdle(now);
                _endTime = now;
            }
            _finished = true;
            return _window.Count == 0 ? null : Playlist();
        }
    }

    internal bool TryGetSegment(string publicFileName, DateTimeOffset now, out string sourceFileName, out long offsetTicks)
    {
        lock (_gate)
        {
            var segment = _retained.TryGetValue(publicFileName, out var old) && now < old.Until ? old.Segment :
                WindowStillReadable(now) ? _window.Find(s => s.PublicFile == publicFileName) : null;
            sourceFileName = segment?.File ?? "";
            offsetTicks = segment?.Offset ?? 0;
            return segment != null;
        }
    }

    internal IReadOnlyCollection<string> GetRetainedSourceFiles(DateTimeOffset now)
    {
        lock (_gate)
        {
            PruneRetained(now);
            var names = _retained.Values.Where(item => !item.Segment.IsRetry).Select(item => item.Segment.File).ToHashSet(StringComparer.Ordinal);
            if (WindowStillReadable(now))
                foreach (var segment in _window.Where(s => !s.IsRetry)) names.Add(segment.File);
            return names;
        }
    }

    private bool WindowStillReadable(DateTimeOffset now) => _window.Count > 0 &&
        now - (_finished ? _endTime : _lastRequest) <= Retention(0);

    private void PruneRetained(DateTimeOffset now)
    {
        foreach (var item in _retained.Where(pair => pair.Value.Until <= now).ToArray())
            _retained.Remove(item.Key);
    }

    private void ResetIdle(DateTimeOffset now)
    {
        // A later viewer must tune a real feed again. Keep the public numbering monotonic.
        _firstSequence += _window.Count;
        _removedDiscontinuities += _window.Count(s => s.Discontinuity);
        foreach (var segment in _window)
        {
            var expiry = _lastRequest + Retention(segment.Duration);
            if (expiry > now) _retained[segment.PublicFile] = new(segment, expiry);
        }
        _window.Clear();
        _recoveryChecks.Clear();
        _realSession = null;
        _lastRealSequence = -1;
        _nextClock = null;
        _realOffset = 0;
        _retrying = false;
        _targetDuration = 0;
    }

    private static TimeSpan Grace(int targetDuration) => TimeSpan.FromSeconds(Math.Clamp(targetDuration * 2d + 1, 9, 25));

    private bool CanInsertRetry => _nextClock.HasValue && _videoCodec is PlaybackVideoCodec.Avc or PlaybackVideoCodec.Hevc;

    private static long? ReadClock(string file) => TimedTransportStream.TryReadVideoClock(file, out long ticks) ? ticks : null;

    private void AppendReal(Source source, string session, string directory, Func<string, bool> isDecodable,
        Func<string, PlaybackVideoCodec> getCodec, Func<string, long?> readClock, DateTimeOffset now)
    {
        var tail = source.Segments[^1];
        bool sameSession = session == _realSession;
        if (sameSession && tail.Sequence <= _lastRealSequence) return;
        bool initial = _window.Count == 0;
        bool recovering = !initial && (_retrying || !sameSession);
        long? recoveryClock = null;
        if (recovering && CanInsertRetry)
        {
            if (source.Segments.Count < 2) return;
            var previous = source.Segments[^2];
            if ((sameSession && previous.Sequence <= _lastRealSequence) || tail.Discontinuity) return;
            if (!Verify(previous.File, directory, isDecodable) || !Verify(tail.File, directory, isDecodable)) return;
            string firstPath = Path.Combine(directory, previous.File);
            recoveryClock = readClock(firstPath);
            if (recoveryClock == null && getCodec(firstPath) is PlaybackVideoCodec.Avc or PlaybackVideoCodec.Hevc) return;
        }

        IEnumerable<SourceSegment> incoming = recovering ? source.Segments.TakeLast(2) : source.Segments;
        if (sameSession) incoming = incoming.Where(s => s.Sequence > _lastRealSequence);
        bool first = true, codecMayHaveChanged = !sameSession;
        foreach (var s in incoming)
        {
            if (initial && first)
            {
                _firstSequence = Math.Max(_firstSequence, s.Sequence);
                // The public target is fixed for this presentation. FFmpeg uses stream copy and
                // cuts on source keyframes, so leave room for a longer GOP or a route change.
                double largest = Math.Max(source.TargetDuration, source.Segments.Max(item => item.Duration));
                _targetDuration = Math.Max(MinimumTargetSeconds, (int)Math.Ceiling(largest * 1.5));
            }
            bool boundary = s.Discontinuity || (first && (recovering || (!initial && s.Sequence != _lastRealSequence + 1)));
            DateTimeOffset start = s.ProgramTime ?? source.Written.AddSeconds(-source.Segments
                .Where(item => item.Sequence >= s.Sequence).Sum(item => item.Duration));
            long? rawClock = first && recoveryClock.HasValue ? recoveryClock : readClock(Path.Combine(directory, s.File));
            if (first && recovering && rawClock == null)
            {
                _nextClock = null;
                _realOffset = 0;
            }
            long? mappedClock = rawClock.HasValue ? (rawClock.Value + _realOffset) & ClockMask : null;
            if (mappedClock is { } mapped && _nextClock is { } expected)
            {
                // Some upstreams reset timestamps without a discontinuity tag. Compare modulo
                // 2^33 so a natural MPEG clock wrap does not cause a second clock adjustment.
                long drift = ((mapped - expected + ClockWrap / 2) & ClockMask) - ClockWrap / 2;
                boundary |= Math.Abs(drift) > 90000;
                if (boundary)
                {
                    _realOffset = (expected - rawClock!.Value) & ClockMask;
                    mappedClock = expected;
                }
            }
            _nextClock = ((mappedClock ?? _nextClock) + (long)Math.Round(s.Duration * 90000)) & ClockMask;
            Append(new(s.File, s.Duration, boundary, start, false, _realOffset), now);
            codecMayHaveChanged |= s.Discontinuity;
            first = false;
        }
        if (codecMayHaveChanged)
        {
            _videoCodec = PlaybackVideoCodec.Unknown;
            _codecReadAttempts = 0;
        }
        // A muxer session normally keeps its PMT stream types. Retry an incomplete opening table
        // on a few *new* segments. Never inject AVC into an unrecognized or audio-only service.
        if (_videoCodec == PlaybackVideoCodec.Unknown && _codecReadAttempts < 3)
        {
            _codecReadAttempts++;
            _videoCodec = getCodec(Path.Combine(directory, tail.File));
        }
        _realSession = session;
        _lastRealSequence = tail.Sequence;
        _stallGrace = Grace(source.TargetDuration);
        // Repeated HTTP reads of an unchanging media tail are not evidence of progress.
        _lastRealAdvance = source.Written < now ? source.Written : now;
        _retrying = false;
    }

    private bool Verify(string name, string directory, Func<string, bool> isDecodable)
    {
        if (_recoveryChecks.TryGetValue(name, out bool known)) return known;
        if (_recoveryChecks.Count >= WindowSegments * 2) _recoveryChecks.Clear();
        try { return _recoveryChecks[name] = isDecodable(Path.Combine(directory, name)); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void AppendRetryUntil(DateTimeOffset now)
    {
        // At most one slot per media duration, regardless of simultaneous viewers or refresh rate.
        // ResetIdle caps catch-up after long pauses.
        while (_nextRetryAt <= now)
        {
            bool boundary = !_window[^1].IsRetry;
            long slot = boundary ? Math.Max(_lastSlot + 1, (long)(_nextRetryAt.ToUnixTimeMilliseconds() / (1000d * RetryMedia.NominalDurationSeconds))) : _lastSlot + 1;
            long rawClock = RetryMedia.GetStartTicks90k(slot);
            int durationTicks = RetryMedia.GetDurationTicks90k(slot);
            double durationSeconds = durationTicks / 90000d;
            long offset = (_nextClock!.Value - rawClock) & ClockMask;
            Append(new(RetryName(slot, _videoCodec == PlaybackVideoCodec.Hevc), durationSeconds, boundary, _nextRetryAt, true, offset), now);
            _nextClock = (_nextClock.Value + durationTicks) & ClockMask;
            _lastSlot = slot;
            _nextRetryAt = _nextRetryAt.AddSeconds(durationSeconds);
        }
    }

    private static string RetryName(long slot, bool hevc) =>
        string.Create(CultureInfo.InvariantCulture, $"retry-{(hevc ? "hevc-" : "")}{slot}.ts");

    private TimeSpan Retention(double duration) =>
        TimeSpan.FromSeconds(Math.Max(Globals.HLS_SEGMENT_RETENTION_SECONDS, _window.Sum(s => s.Duration) + duration));

    private void Append(Segment segment, DateTimeOffset now)
    {
        if (_window.Count > 0)
        {
            var previous = _window[^1];
            // Two source clocks may overlap at a hand-off. Avoid an ambiguous public PDT.
            var earliest = previous.ProgramTime.AddSeconds(previous.Duration);
            if (segment.ProgramTime < earliest) segment = segment with { ProgramTime = earliest };
        }
        if (_window.Count >= WindowSegments)
        {
            var removed = _window[0];
            _retained[removed.PublicFile] = new(removed, now + Retention(removed.Duration));
            _window.RemoveAt(0);
            _firstSequence++;
            if (removed.Discontinuity) _removedDiscontinuities++;
        }
        _window.Add(segment);
    }

    private string Playlist()
    {
        var output = new StringBuilder();
        output.Append("#EXTM3U\n#EXT-X-VERSION:3\n");
        output.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{_targetDuration}\n#EXT-X-MEDIA-SEQUENCE:{_firstSequence}\n#EXT-X-DISCONTINUITY-SEQUENCE:{_removedDiscontinuities}\n");
        foreach (var s in _window)
        {
            if (s.Discontinuity) output.Append("#EXT-X-DISCONTINUITY\n");
            output.Append(CultureInfo.InvariantCulture, $"#EXT-X-PROGRAM-DATE-TIME:{s.ProgramTime.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}\n#EXTINF:{s.Duration:0.######},\n");
            output.Append(s.PublicFile).Append('\n');
        }
        if (_finished) output.Append("#EXT-X-ENDLIST\n");
        return output.ToString();
    }

    private static Source? ReadSource(string directory, string? session)
    {
        if (session == null || !Guid.TryParseExact(session, "N", out _)) return null;
        const string sequenceTag = "#EXT-X-MEDIA-SEQUENCE:", durationTag = "#EXTINF:", targetTag = "#EXT-X-TARGETDURATION:", dateTag = "#EXT-X-PROGRAM-DATE-TIME:";
        var file = new FileInfo(Path.Combine(directory, "stream.m3u8"));
        try
        {
            var written = file.LastWriteTimeUtc;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > 131072) return null;
            using var reader = new StreamReader(stream);
            if (reader.ReadLine() != "#EXTM3U") return null;
            var records = new List<SourceSegment>();
            string prefix = $"segment_{session}_";
            long sequence = -1;
            int target = 0;
            double duration = 0;
            DateTimeOffset? programTime = null;
            bool boundary = false;
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith(sequenceTag, StringComparison.Ordinal))
                {
                    if (!long.TryParse(line.AsSpan(sequenceTag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out sequence) ||
                        sequence < 0 || sequence > long.MaxValue - 65536) return null;
                }
                else if (line.StartsWith(targetTag, StringComparison.Ordinal))
                {
                    if (!int.TryParse(line.AsSpan(targetTag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out target) || target is < 1 or > 86400) return null;
                }
                else if (line.StartsWith(durationTag, StringComparison.Ordinal))
                {
                    var value = line.AsSpan(durationTag.Length);
                    int comma = value.IndexOf(',');
                    if (comma >= 0) value = value[..comma];
                    if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out duration) || duration is <= 0 or > 86400) return null;
                }
                else if (line.StartsWith(dateTag, StringComparison.Ordinal) &&
                    DateTimeOffset.TryParse(line.AsSpan(dateTag.Length), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp)) programTime = stamp;
                else if (line == "#EXT-X-DISCONTINUITY") boundary = true;
                else if (line.Length > 0 && line[0] != '#')
                {
                    if (sequence < 0 || duration <= 0 || !line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(".ts", StringComparison.Ordinal) ||
                        !long.TryParse(line.AsSpan(prefix.Length, line.Length - prefix.Length - 3), NumberStyles.None, CultureInfo.InvariantCulture, out long number) ||
                        number != sequence) return null;
                    var ts = new FileInfo(Path.Combine(directory, line));
                    if (ts.Exists && ts.Length > 0) records.Add(new(sequence, line, duration, boundary, programTime));
                    else records.Clear(); // Only a contiguous, already-published suffix may be advertised.
                    sequence++;
                    duration = 0;
                    boundary = false;
                    programTime = null;
                }
            }
            return records.Count == 0 || target == 0 ? null : new(records.TakeLast(WindowSegments).ToArray(), target, written);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
