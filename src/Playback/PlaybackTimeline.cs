using System.Globalization;
using System.Text;
using System.Text.Json;
using LiveStreamGateway;

/// <summary>The playlist seen by viewers. The recovery manager continues to read FFmpeg's own playlist.</summary>
internal sealed class PlaybackTimeline(
    PlaybackVideoCodec lastLiveCodec = PlaybackVideoCodec.Unknown,
    string? checkpointPath = null)
{
    private const int WindowSegments = 15;
    private const int MinimumTargetSeconds = 8;
    // Eight ready-to-read 3.4s parts exceed three target durations. A tuner can open and probe
    // the offline service immediately, without waiting in real time for an initial HLS window.
    private const int WaitingStartupSegments = 8;
    private const int WakingStartupSegments = 2;
    private const long ClockWrap = 1L << 33;
    private const long ClockMask = ClockWrap - 1;
    // 从低位 1 秒起步，远离 2^33 (~26.51h) 回绕悬崖，避免冷启动不久就触发 33-bit 回绕撕裂。
    internal const long InitialWaitingClock = 90_000;
    private const long MaxSafeCheckpointClock = ClockWrap - 3600L * 90_000;
    private static readonly TimeSpan ViewerTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CheckpointWriteInterval = TimeSpan.FromSeconds(3);
    private readonly object _gate = new();
    private readonly string? _checkpointPath = checkpointPath;
    private readonly List<Segment> _window = [];
    private readonly Dictionary<string, Retained> _retained = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _recoveryChecks = new(StringComparer.Ordinal);
    private long _firstSequence, _removedDiscontinuities, _lastRealSequence = -1, _lastSlot = -1;
    private string? _realSession;
    private DateTimeOffset _lastRequest, _lastRealAdvance, _nextRetryAt, _endTime, _lastCheckpointSaved;
    private int _targetDuration;
    private long? _nextClock;
    private long? _nextAudioClock;
    private long _realOffset;
    private PlaybackVideoCodec _videoCodec;
    private PlaybackVideoCodec _waitingCodec, _nativeCodec;
    private string? _nativeSegment;
    private bool _shortenGops;
    private bool _useReorderedAvcSlate;
    private bool _checkpointChecked;
    private int _codecReadAttempts;
    private TimeSpan _stallGrace = TimeSpan.FromSeconds(10);
    private enum Picture { Live, Retry, Waiting, Waking }
    private Picture _picture;
    private bool _finished;
    internal PlaybackVideoCodec LastLiveCodec { get; private set; } = lastLiveCodec;

    private sealed record TimelineCheckpoint(
        DateTimeOffset SavedAtUtc,
        long NextVideoClock,
        long? NextAudioClock,
        long NextSequence,
        PlaybackVideoCodec LastLiveCodec);

    private sealed record Segment(string File, double Duration, bool Discontinuity, DateTimeOffset ProgramTime, Picture Picture, long Offset)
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

    internal bool IsShowingSlate(DateTimeOffset now)
    {
        lock (_gate) return _picture != Picture.Live && !_finished && now - _lastRequest < ViewerTimeout;
    }

    internal string? Render(string channelDirectory, string? sourceSessionId, DateTimeOffset now, Func<string, bool> isDecodable,
        Func<string, PlaybackVideoCodec>? getCodec = null, Func<string, long?>? readVideoClock = null,
        bool confirmedOffline = false, bool sourceError = false,
        Func<PlaybackVideoCodec, PlaybackVideoCodec, bool, string?>? selectCompatibleSession = null,
        bool useReorderedAvcSlate = false, bool waking = false, bool verifyOpening = false)
    {
        lock (_gate)
        {
            if (_finished) return null;
            // An older request can carry the previous process ID after a newer request recovered.
            if (now < _lastRequest) return _window.Count == 0 ? null : Playlist();
            PruneRetained(now);
            if (_window.Count > 0 && now - _lastRequest >= ViewerTimeout) ResetIdle(now);
            if (_window.Count == 0 && !_checkpointChecked)
            {
                _checkpointChecked = true;
                TryRestoreCheckpoint(now);
            }
            _useReorderedAvcSlate = useReorderedAvcSlate;

            getCodec ??= PlaybackSegmentValidation.GetVideoCodec;
            bool noNativeSession = sourceSessionId == null;
            if (waking && _window.Count == 0)
            {
                BeginOpeningSlate(now, Picture.Waking);
                AppendSlateUntil(now);
            }
            var source = ReadSource(channelDirectory, sourceSessionId);
            if (source != null && _waitingCodec != PlaybackVideoCodec.Unknown && now - source.Written <= Grace(source.TargetDuration))
                source = SelectWaitingSource(source, ref sourceSessionId, channelDirectory, getCodec, selectCompatibleSession);
            if (source != null && now - source.Written <= Grace(source.TargetDuration))
                AppendReal(source, sourceSessionId!, channelDirectory, isDecodable, getCodec,
                    readVideoClock, now, verifyOpening);
            if (confirmedOffline && noNativeSession && _picture != Picture.Waiting)
            {
                BeginOpeningSlate(now, Picture.Waiting);
            }
            if (_window.Count == 0 && _picture == Picture.Live) return null;

            bool replaced = _realSession != sourceSessionId;
            if (sourceError && noNativeSession && _picture is Picture.Waiting or Picture.Waking)
                _picture = Picture.Retry;
            else if (_picture == Picture.Live && CanInsertRetry && (replaced || now - _lastRealAdvance >= _stallGrace))
            {
                _picture = Picture.Retry;
                _nextRetryAt = now;
            }
            if (_picture != Picture.Live) AppendSlateUntil(now);
            _lastRequest = now;
            SaveCheckpointIfDue(now);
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
            DeleteCheckpoint();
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
            var names = _retained.Values.Where(item => item.Segment.Picture == Picture.Live).Select(item => item.Segment.File).ToHashSet(StringComparer.Ordinal);
            if (WindowStillReadable(now))
                foreach (var segment in _window.Where(s => s.Picture == Picture.Live)) names.Add(segment.File);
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
        // The next viewer starts a fresh presentation. Keep the public numbering monotonic.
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
        _nextAudioClock = null;
        _realOffset = 0;
        _waitingCodec = _nativeCodec = PlaybackVideoCodec.Unknown;
        _nativeSegment = null;
        _shortenGops = false;
        _picture = Picture.Live;
        _targetDuration = 0;
        DeleteCheckpoint();
    }

    private static TimeSpan Grace(int targetDuration) => TimeSpan.FromSeconds(Math.Clamp(targetDuration * 2d + 1, 9, 25));

    private bool CanInsertRetry => _nextClock.HasValue && _videoCodec is PlaybackVideoCodec.Avc or PlaybackVideoCodec.Hevc;
    private bool CanWakeFromOnePart => _picture == Picture.Waking && _nativeCodec == _waitingCodec && !_shortenGops;

    private static long? ReadClock(string file) => TimedTransportStream.TryReadVideoClock(file, out long ticks) ? ticks : null;

    private static SegmentClockBounds? ReadClockBounds(string file) =>
        TimedTransportStream.TryReadClockBounds(file, out var bounds) ? bounds : null;

    private void TryRestoreCheckpoint(DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(_checkpointPath)) return;
        try
        {
            if (!File.Exists(_checkpointPath)) return;
            var saved = JsonSerializer.Deserialize<TimelineCheckpoint>(File.ReadAllText(_checkpointPath, Encoding.UTF8));
            if (saved == null) return;
            var age = now - saved.SavedAtUtc;
            if (age <= TimeSpan.Zero || age >= ViewerTimeout ||
                saved.NextVideoClock < 0 || saved.NextVideoClock >= MaxSafeCheckpointClock)
            {
                DeleteCheckpoint();
                return;
            }
            // 仅在 2 分钟内确有活跃观看端时延续时钟，避免跨网关重启回退到 1.4s 触发 Jellyfin +26.5h 回绕。
            long elapsedTicks = Math.Clamp((long)Math.Round(age.TotalSeconds * 90_000), 90_000, 120L * 90_000);
            _nextClock = (saved.NextVideoClock + elapsedTicks) & ClockMask;
            _nextAudioClock = saved.NextAudioClock.HasValue
                ? (saved.NextAudioClock.Value + elapsedTicks) & ClockMask
                : _nextClock;
            if (saved.NextSequence > _firstSequence) _firstSequence = saved.NextSequence;
            if (LastLiveCodec == PlaybackVideoCodec.Unknown &&
                saved.LastLiveCodec is PlaybackVideoCodec.Avc or PlaybackVideoCodec.Hevc)
                LastLiveCodec = saved.LastLiveCodec;
        }
        catch { }
    }

    internal void FlushCheckpoint()
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(_checkpointPath) || !_nextClock.HasValue || _window.Count == 0 || _finished) return;
            _lastCheckpointSaved = DateTimeOffset.MinValue;
            SaveCheckpointIfDue(_lastRequest == default ? DateTimeOffset.UtcNow : _lastRequest);
        }
    }

    private void SaveCheckpointIfDue(DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(_checkpointPath) || !_nextClock.HasValue || _window.Count == 0) return;
        if (now - _lastCheckpointSaved < CheckpointWriteInterval) return;
        try
        {
            string? dir = Path.GetDirectoryName(_checkpointPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var snapshot = new TimelineCheckpoint(
                now,
                _nextClock.Value,
                _nextAudioClock,
                _firstSequence + _window.Count,
                LastLiveCodec);
            string tmp = _checkpointPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot), Encoding.UTF8);
            File.Move(tmp, _checkpointPath, overwrite: true);
            _lastCheckpointSaved = now;
        }
        catch { }
    }

    private void DeleteCheckpoint()
    {
        if (string.IsNullOrEmpty(_checkpointPath)) return;
        try { if (File.Exists(_checkpointPath)) File.Delete(_checkpointPath); }
        catch { }
    }

    private Source? SelectWaitingSource(Source source, ref string? sessionId, string directory, Func<string, PlaybackVideoCodec> getCodec,
        Func<PlaybackVideoCodec, PlaybackVideoCodec, bool, string?>? selectCompatibleSession)
    {
        // Use the muxer's local PMT, without any additional upstream request. Retry an incomplete PMT.
        string tail = source.Segments[^1].File;
        if (tail != _nativeSegment || _nativeCodec == PlaybackVideoCodec.Unknown)
        {
            _nativeCodec = getCodec(Path.Combine(directory, tail));
            _nativeSegment = tail;
        }
        if (_nativeCodec == PlaybackVideoCodec.Unknown) return null;
        if (_nativeCodec == PlaybackVideoCodec.Unsupported) return source;
        LastLiveCodec = _nativeCodec;
        // A target duration already issued to the tuner is fixed. Only latch conversion if a
        // segment about to be published rounds above it; keep the choice until this tune ends.
        var incoming = _realSession == sessionId && _picture == Picture.Live
            ? source.Segments.Where(s => s.Sequence > _lastRealSequence) : source.Segments.TakeLast(2);
        _shortenGops |= incoming.Any(s => s.Duration >= _targetDuration + 0.5);
        string? compatibleId = selectCompatibleSession?.Invoke(_nativeCodec, _waitingCodec, _shortenGops);
        if (_nativeCodec != _waitingCodec || _shortenGops)
        {
            sessionId = compatibleId;
            if (compatibleId == null || (_picture != Picture.Live && source.Segments.Count < 2)) return null;
            var compatible = ReadSource(directory, compatibleId, $"compat-{compatibleId}.m3u8");
            // A long native GOP arrives in bursts. The short output segment duration is not the
            // upstream's expected interval between arrivals.
            return compatible == null ? null : compatible with { TargetDuration = Math.Max(source.TargetDuration, compatible.TargetDuration) };
        }
        if (_picture != Picture.Live && source.Segments.Count >= 2 &&
            getCodec(Path.Combine(directory, source.Segments[^2].File)) != _waitingCodec)
        {
            // A codec change straddles this pair. Only a waking viewer can join the matching tail alone.
            return CanWakeFromOnePart ? source with { Segments = [source.Segments[^1]] } : null;
        }
        return source;
    }

    private void AppendReal(Source source, string session, string directory, Func<string, bool> isDecodable,
        Func<string, PlaybackVideoCodec> getCodec, Func<string, long?>? customReadClock, DateTimeOffset now, bool verifyOpening)
    {
        var tail = source.Segments[^1];
        bool sameSession = session == _realSession;
        if (sameSession && tail.Sequence <= _lastRealSequence) return;
        bool initial = _window.Count == 0;
        bool recovering = !initial && (_picture != Picture.Live || !sameSession);
        bool directWake = initial && verifyOpening;
        bool useTailOnly = false;
        SegmentClockBounds? recoveryBounds = null;
        long? recoveryClock = null;
        bool ReadJoinClock(string file, bool requireClock)
        {
            string firstPath = Path.Combine(directory, file);
            if (customReadClock != null)
                recoveryClock = customReadClock(firstPath);
            else
            {
                recoveryBounds = ReadClockBounds(firstPath);
                recoveryClock = recoveryBounds?.FirstVideoDts ?? ReadClock(firstPath);
            }
            return recoveryClock.HasValue || (!requireClock && getCodec(firstPath) is not (PlaybackVideoCodec.Avc or PlaybackVideoCodec.Hevc));
        }
        if (directWake || (recovering && CanInsertRetry))
        {
            bool canUseTailOnly = directWake || CanWakeFromOnePart;
            bool pairReady = false;
            if (!directWake && source.Segments.Count >= 2 && !tail.Discontinuity)
            {
                var previous = source.Segments[^2];
                pairReady = (!sameSession || previous.Sequence > _lastRealSequence) &&
                    Verify(previous.File, directory, isDecodable) && ReadJoinClock(previous.File, requireClock: false);
            }
            if ((!pairReady && !canUseTailOnly) || !Verify(tail.File, directory, isDecodable)) return;
            if (!pairReady)
            {
                if (!ReadJoinClock(tail.File, requireClock: true)) return;
                useTailOnly = true;
            }
        }

        IEnumerable<SourceSegment> incoming = useTailOnly ? [tail] : recovering ? source.Segments.TakeLast(2) : source.Segments;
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
            string fullPath = Path.Combine(directory, s.File);
            SegmentClockBounds? bounds = null;
            long? rawClock;
            if (customReadClock != null)
            {
                rawClock = first && recoveryClock.HasValue ? recoveryClock : customReadClock(fullPath);
            }
            else
            {
                bounds = first && recoveryBounds.HasValue ? recoveryBounds : ReadClockBounds(fullPath);
                rawClock = bounds?.FirstVideoDts ?? (first && recoveryClock.HasValue ? recoveryClock : ReadClock(fullPath));
            }
            if (first && recovering && rawClock == null)
            {
                _nextClock = null;
                _nextAudioClock = null;
                _realOffset = 0;
            }
            long? mappedClock = rawClock.HasValue ? (rawClock.Value + _realOffset) & ClockMask : null;
            if (mappedClock is { } mapped && _nextClock is { } expected)
            {
                // Some upstreams reset timestamps without a discontinuity tag. Compare modulo
                // 2^33 so a natural MPEG clock wrap does not cause a second clock adjustment.
                // 仅在 >1s 真正跳变（或显式边界/恢复/跨重启）时重对齐，避免因正常多帧音频 PES 交织制造伪 discontinuity。
                long drift = TimedTransportStream.ClockDiff(mapped, expected);
                boundary |= Math.Abs(drift) > 90000;
                if (boundary)
                {
                    // 同时保障视频 DTS 与音频 PTS 均不倒退，避免恢复直播时触发音频 Non-monotonic DTS。
                    long targetVideo = expected;
                    if (bounds?.FirstAudioPts is { } firstAudio && _nextAudioClock is { } expectedAudioClock)
                    {
                        if (first && recovering && _window[^1].Picture == Picture.Waking)
                        {
                            var slate = _window[^1];
                            long? end = RetryMedia.GetWakingAudioEndTicks90k(_lastSlot,
                                slate.File.StartsWith("waking-hevc-", StringComparison.Ordinal),
                                slate.File.StartsWith("waking-reorder-", StringComparison.Ordinal));
                            if (end.HasValue)
                            {
                                long audioEnd = (end.Value + slate.Offset) & ClockMask;
                                if (TimedTransportStream.ClockDiff(audioEnd, expectedAudioClock) > 0)
                                    expectedAudioClock = audioEnd;
                            }
                        }
                        long avLead = TimedTransportStream.ClockDiff(rawClock!.Value, firstAudio);
                        if (Math.Abs(avLead) <= 15L * 90_000)
                        {
                            long minVideoForAudio = (expectedAudioClock + avLead) & ClockMask;
                            if (TimedTransportStream.ClockDiff(minVideoForAudio, targetVideo) > 0)
                                targetVideo = minVideoForAudio;
                        }
                    }
                    _realOffset = (targetVideo - rawClock!.Value) & ClockMask;
                    mappedClock = targetVideo;
                }
            }
            long durationTicks = (long)Math.Round(s.Duration * 90000);
            long? estimatedNext = (mappedClock ?? _nextClock) is { } baseClock ? (baseClock + durationTicks) & ClockMask : null;
            if (bounds is { } actualBounds)
            {
                long measuredVideoEnd = (actualBounds.LastVideoEnd + _realOffset) & ClockMask;
                _nextClock = estimatedNext.HasValue && TimedTransportStream.ClockDiff(estimatedNext.Value, measuredVideoEnd) > 0
                    ? estimatedNext.Value : measuredVideoEnd;
                if (actualBounds.LastAudioEnd is { } rawAudioEnd)
                    _nextAudioClock = (rawAudioEnd + _realOffset) & ClockMask;
                else if (actualBounds.FirstAudioPts is { } rawAudioFirst)
                    _nextAudioClock = (rawAudioFirst + _realOffset + durationTicks) & ClockMask;
            }
            else
            {
                _nextClock = estimatedNext;
                if (_nextAudioClock.HasValue)
                    _nextAudioClock = (_nextAudioClock.Value + durationTicks) & ClockMask;
            }
            Append(new(s.File, s.Duration, boundary, start, Picture.Live, _realOffset), now);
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
            if (_waitingCodec == PlaybackVideoCodec.Unknown && _videoCodec is (PlaybackVideoCodec.Avc or PlaybackVideoCodec.Hevc))
                LastLiveCodec = _videoCodec;
        }
        _realSession = session;
        _lastRealSequence = tail.Sequence;
        _stallGrace = Grace(source.TargetDuration);
        // Repeated HTTP reads of an unchanging media tail are not evidence of progress.
        _lastRealAdvance = source.Written < now ? source.Written : now;
        _picture = Picture.Live;
    }

    private bool Verify(string name, string directory, Func<string, bool> isDecodable)
    {
        if (_recoveryChecks.TryGetValue(name, out bool known)) return known;
        if (_recoveryChecks.Count >= WindowSegments * 2) _recoveryChecks.Clear();
        try { return _recoveryChecks[name] = isDecodable(Path.Combine(directory, name)); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void BeginOpeningSlate(DateTimeOffset now, Picture picture)
    {
        if (_window.Count == 0)
        {
            int openingCount = picture == Picture.Waking ? WakingStartupSegments : WaitingStartupSegments;
            long firstSlot = Math.Max(_lastSlot + 1, SlotAt(now) - openingCount + 1);
            _firstSequence = Math.Max(_firstSequence, firstSlot);
            // Native Huya playlists use epoch-based sequences. A tuner still polling across
            // a gateway restart must also see an advancing sequence in the waiting playlist.
            if (_useReorderedAvcSlate) _firstSequence = Math.Max(_firstSequence, now.ToUnixTimeSeconds());
            _targetDuration = MinimumTargetSeconds;
            if (!_nextClock.HasValue)
            {
                _nextClock = InitialWaitingClock;
                _nextAudioClock = InitialWaitingClock;
            }
            _lastSlot = firstSlot - 1;
            _nextRetryAt = now;
            for (int i = 0; i < openingCount - 1; i++)
                _nextRetryAt -= TimeSpan.FromSeconds(RetryMedia.GetDurationTicks90k(firstSlot + i) / 90000d);
        }
        else if (_picture == Picture.Live)
        {
            _nextRetryAt = now;
        }
        if (_waitingCodec == PlaybackVideoCodec.Unknown)
            _waitingCodec = LastLiveCodec == PlaybackVideoCodec.Hevc ? PlaybackVideoCodec.Hevc : PlaybackVideoCodec.Avc;
        _videoCodec = _waitingCodec;
        _picture = picture;
    }

    private static long SlotAt(DateTimeOffset time) => Math.Max(0L,
        (long)(time.ToUnixTimeMilliseconds() / (1000d * RetryMedia.NominalDurationSeconds)));

    private void AppendSlateUntil(DateTimeOffset now)
    {
        // At most one slot per media duration, regardless of simultaneous viewers or refresh rate.
        // ResetIdle caps catch-up after long pauses.
        while (_nextRetryAt <= now)
        {
            bool boundary = _window.Count > 0 && _window[^1].Picture != _picture;
            long slot = boundary ? Math.Max(_lastSlot + 1, SlotAt(_nextRetryAt)) : _lastSlot + 1;
            long rawClock = RetryMedia.GetStartTicks90k(slot);
            int durationTicks = RetryMedia.GetDurationTicks90k(slot);
            double durationSeconds = durationTicks / 90000d;
            long startClock = _nextClock ?? InitialWaitingClock;
            if (_nextAudioClock is { } audioNext && TimedTransportStream.ClockDiff(audioNext, startClock) > 0)
                startClock = audioNext;
            long offset = (startClock - rawClock) & ClockMask;
            string prefix = _picture switch { Picture.Waiting => "waiting-", Picture.Waking => "waking-", _ => "retry-" };
            // Jellyfin probes the first AVC segment to decide how many reordered frames to keep.
            string variant = _videoCodec == PlaybackVideoCodec.Hevc ? "hevc-" : _useReorderedAvcSlate ? "reorder-" : "";
            string file = string.Create(CultureInfo.InvariantCulture, $"{prefix}{variant}{slot}.ts");
            Append(new(file, durationSeconds, boundary, _nextRetryAt, _picture, offset), now);
            _nextClock = (startClock + durationTicks) & ClockMask;
            _nextAudioClock = _nextClock;
            _lastSlot = slot;
            _nextRetryAt += TimeSpan.FromSeconds(durationSeconds);
        }
    }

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

    internal static (long Sequence, double Duration)[] ReadPublishedDurations(string directory, string sourceSession) =>
        ReadSource(directory, sourceSession)?.Segments.Select(s => (s.Sequence, s.Duration)).ToArray() ?? [];

    internal static (long Sequence, string File)[] ReadCompatibilityInput(string directory, string sourceSession, long? after)
    {
        var source = ReadSource(directory, sourceSession);
        if (source == null) return [];
        var next = after.HasValue ? source.Segments.Where(s => s.Sequence > after.Value) : source.Segments.TakeLast(2);
        return next.Select(s => (s.Sequence, s.File)).ToArray();
    }

    private static Source? ReadSource(string directory, string? session, string manifestName = "stream.m3u8")
    {
        if (session == null || !Guid.TryParseExact(session, "N", out _)) return null;
        const string sequenceTag = "#EXT-X-MEDIA-SEQUENCE:", durationTag = "#EXTINF:", targetTag = "#EXT-X-TARGETDURATION:", dateTag = "#EXT-X-PROGRAM-DATE-TIME:";
        var file = new FileInfo(Path.Combine(directory, manifestName));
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
