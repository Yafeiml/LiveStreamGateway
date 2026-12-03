using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LiveStreamGateway;

public partial class StreamManagerService
{
    private readonly ConcurrentDictionary<string, HuyaChannelLineState> _huyaLineStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HuyaProbeJob> _huyaProbeJobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, HuyaProbeJob> _allHuyaProbeJobs = new();
    private readonly CancellationTokenSource _huyaProbeStop = new();
    private readonly SemaphoreSlim _huyaProbeSlots = new(2, 2);
    private readonly HttpClient _huyaProbeClient;
    private static HttpClient CreateHuyaProbeClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed record HuyaProbeBatch(IReadOnlyList<HuyaLineProbeResult> Results, bool Cancelled, DateTime CompletedAtUtc);
    private sealed record HuyaProbeJob(Guid Id, DateTime StartedAtUtc, string Fingerprint, string SessionId, long Generation,
        string CurrentLineKey, HuyaExtractor Extractor, HuyaLineCandidate[] Candidates,
        CancellationTokenSource Cancellation, Task<HuyaProbeBatch> Task)
    {
        // A production stall can justify a switch only while this output tail stays put.
        internal HlsOutputProgress? OutputAtStart { get; init; }
        internal bool StartedForStalledLoss { get; init; }
        internal bool StartedForFinalLoss { get; init; }
        internal bool StartedForTimeoutExit { get; init; }
    }

    private enum HuyaSwitchEvidence { ProbeQuality, StalledLoss, FinalSegmentLoss, PlaylistTimeoutExit }
    private sealed record HuyaLineSwitch(string Key, HuyaSwitchEvidence Evidence);

    internal static string SourceFingerprint(ChannelConfig channel)
    {
        // Length-prefix fields: neither concatenation collisions nor credentials in logs/state keys.
        string[] fields = [(channel.Platform ?? "").ToLowerInvariant(), channel.Url ?? "",
            channel.Quality ?? "", channel.Cookies ?? ""];
        if (fields[0] == "youtube" && channel.TitleFilter != null)
            fields = [.. fields, channel.TitleFilter.ToUpperInvariant()];
        string canonical = string.Concat(fields.Select(value => $"{value.Length}:{value}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static ChannelConfig SnapshotChannel(ChannelConfig source) => new()
    {
        Id = source.Id, Name = source.Name, Platform = source.Platform, Url = source.Url,
        Quality = source.Quality, Cookies = source.Cookies, CookieProfileKey = source.CookieProfileKey,
        Enable = source.Enable, AutoSleep = source.AutoSleep, TitleFilter = source.TitleFilter
    };

    private HuyaChannelLineState GetHuyaLineState(ChannelConfig channel)
    {
        string fingerprint = SourceFingerprint(channel);
        var state = _huyaLineStates.GetOrAdd(channel.Id, _ => new HuyaChannelLineState(fingerprint));
        bool changed;
        lock (state) changed = state.ResetSource(fingerprint);
        if (changed)
        {
            CancelHuyaProbe(channel.Id);
            Globals.Extractors.TryRemove(channel.Id, out _);
            Globals.M3u8Cache.TryRemove(channel.Id, out _);
        }
        return state;
    }

    private void RecordHuyaTransportFailure(MediaFaultSignal signal)
    {
        if (!_huyaLineStates.TryGetValue(signal.ChannelId, out var state)) return;
        bool added;
        int failures;
        lock (state)
        {
            if (signal.FinalSegmentLoss)
                state.RecordFinalSegmentLoss(signal.SessionId, signal.RouteGeneration,
                    signal.SegmentIdentity, signal.OccurredAtUtc, DateTime.UtcNow);
            added = state.RecordTransportFailure(signal.SessionId, signal.RouteGeneration,
                signal.SegmentIdentity, signal.OccurredAtUtc, DateTime.UtcNow);
            failures = state.RecentDistinctFailureCount(DateTime.UtcNow);
        }
        if (!added) return;
        Globals.RecordContinuitySignal(signal.ChannelId, signal.Category);
        LogHuyaEvent(signal.ChannelId, "transport-failure",
            $"category={signal.Category} session={ShortSessionId(signal.SessionId)} generation={signal.RouteGeneration} distinctFailures={failures}" +
            (signal.FinalSegmentLoss ? " finalSkip=true" : ""));
    }

    private static bool IsOutputStale(HlsOutputProgress? output, StreamingSession session, DateTime now)
    {
        int startupTimeout = Globals.Config.StartupTimeoutSeconds > 0 ? Globals.Config.StartupTimeoutSeconds : 30;
        return output == null
            ? now - session.CreatedAtUtc >= TimeSpan.FromSeconds(startupTimeout)
            : now - output.WrittenAtUtc >= TimeSpan.FromSeconds(STALE_THRESHOLD_SECONDS);
    }

    private static bool SessionHasExited(StreamingSession session)
    {
        try { return session.Process.HasExited; }
        catch (InvalidOperationException) { return true; } // Includes a concurrently disposed Process.
    }

    private async Task RecoverExitedChannelAsync(ChannelConfig channel, StreamingSession session, CancellationToken token)
    {
        if (_stopping || token.IsCancellationRequested ||
            !_sessions.TryGetValue(channel.Id, out var active) || !ReferenceEquals(active, session)) return;
        if (string.Equals(channel.Platform, "huya", StringComparison.OrdinalIgnoreCase) &&
            (session.IsHuyaFlv || await session.HasHuyaPlaylistTimeoutExitAsync(token)) &&
            TryScheduleHuyaProbe(channel, session, afterTimeoutExit: true)) return;
        await TryRecoverChannelAsync(channel, session, "ffmpeg-exited", token);
    }

    /// <summary>Only schedules network work; the manager loop and startup locks never wait on CDN probes.</summary>
    private bool TryScheduleHuyaProbe(ChannelConfig channel, StreamingSession session, bool forceStale = false,
        bool onlyForProductionLoss = false, HuyaProbeJob? followUpProbe = null, bool afterTimeoutExit = false)
    {
        if (!string.Equals(channel.Platform, "huya", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Globals.Extractors.TryGetValue(channel.Id, out var raw) || raw is not HuyaExtractor extractor ||
            extractor.SelectedLine == null || !_huyaLineStates.TryGetValue(channel.Id, out var state)) return false;

        // Ordering matches session creation/shutdown: lifecycle seal, then per-channel state.
        lock (_sessionLifecycleLock)
        {
            if (_stopping || _huyaProbeStop.IsCancellationRequested ||
                !_sessions.TryGetValue(channel.Id, out var active) || !ReferenceEquals(active, session)) return false;
            lock (state)
            {
                DateTime now = DateTime.UtcNow;
                if (!state.IsCurrent(session.SessionId, session.RouteGeneration) ||
                    state.SourceFingerprint != SourceFingerprint(channel)) return false;
                var output = ReadOutputProgress(channel.Id);
                bool stalledLoss = !afterTimeoutExit && state.HasStalledLossOutput(session.SessionId, session.RouteGeneration, now, output);
                bool finalLoss = !afterTimeoutExit && state.HasSustainedFinalLoss(session.SessionId, session.RouteGeneration, now);
                bool productionLoss = stalledLoss || finalLoss;
                if (onlyForProductionLoss && !productionLoss) return false;
                // A normal batch can finish its healthy-current shortcut just as production stalls.
                // Allow that same incident one follow-up with the backups included.
                if (followUpProbe != null && (followUpProbe.StartedForStalledLoss || followUpProbe.StartedForFinalLoss ||
                    !state.IsCurrent(followUpProbe.SessionId, followUpProbe.Generation) ||
                    followUpProbe.Fingerprint != state.SourceFingerprint ||
                    (!finalLoss && followUpProbe.OutputAtStart?.LastSequence != output?.LastSequence))) return false;
                if (_huyaProbeJobs.TryGetValue(channel.Id, out var existing))
                {
                    if (existing.SessionId == session.SessionId && existing.Generation == session.RouteGeneration &&
                        existing.Fingerprint == state.SourceFingerprint &&
                        (!afterTimeoutExit || existing.StartedForTimeoutExit)) return true;
                    CancelHuyaProbe(channel.Id);
                }
                if (afterTimeoutExit && (!CanProbeExitedSession(state, session, now) ||
                    _automaticRetryNotBefore.GetValueOrDefault(channel.Id) > now)) return false;
                bool outputStale = afterTimeoutExit || forceStale || IsOutputStale(output, session, now);
                if (!state.CanProbe(session.SessionId, session.RouteGeneration, now, outputStale || productionLoss,
                    continuingProbe: afterTimeoutExit || followUpProbe != null))
                    return !afterTimeoutExit && (outputStale || productionLoss) && (state.AllCandidatesRetryAtUtc > now ||
                        state.LastProbeAtUtc > now.AddSeconds(-HuyaChannelLineState.ProbeCooldownSeconds));

                var current = extractor.SelectedLine;
                var backups = extractor.Candidates.Where(line =>
                    line.Key != current.Key && !state.IsLineIsolated(line.Key, now)).Take(2).ToArray();
                // All alternatives quarantined: retain the current route and wait, do not
                // fall through into a blind same-route restart on each manager tick.
                if (backups.Length == 0)
                    return !afterTimeoutExit && outputStale && extractor.Candidates.Count > 1;
                // A normal FLV disconnect can replay an old GOP on reconnection. Start a new
                // FFmpeg timeline on the same CDN when a fresh probe shows it can serve FLV.
                bool verifyCurrentOnExit = afterTimeoutExit && session.IsHuyaFlv;
                HuyaLineCandidate[] candidates = afterTimeoutExit && !verifyCurrentOnExit ? backups : [current, .. backups];
                state.MarkProbeStarted(now, afterTimeoutExit);
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_huyaProbeStop.Token);
                cancellation.CancelAfter(TimeSpan.FromSeconds(25));
                var task = Task.Run(() => ProbeHuyaBatchAsync(extractor, current.Key, candidates, productionLoss, verifyCurrentOnExit, cancellation.Token));
                var job = new HuyaProbeJob(Guid.NewGuid(), now, state.SourceFingerprint, session.SessionId,
                    session.RouteGeneration, current.Key, extractor, candidates, cancellation, task)
                    { OutputAtStart = output, StartedForStalledLoss = stalledLoss, StartedForFinalLoss = finalLoss, StartedForTimeoutExit = afterTimeoutExit };
                _huyaProbeJobs[channel.Id] = job;
                _allHuyaProbeJobs[job.Id] = job;
                // Wake the manager only once it can observe both the job and its completed task.
                _ = task.ContinueWith(_ => NotifyConfigChanged(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                LogHuyaEvent(channel.Id, "probe-started",
                    $"session={ShortSessionId(session.SessionId)} generation={session.RouteGeneration} current={current} candidates={candidates.Length}" +
                    (verifyCurrentOnExit ? " trigger=flv-exit" : afterTimeoutExit ? " trigger=playlist-timeout-exit" : finalLoss ? " trigger=final-segment-loss" : ""));
                return true;
            }
        }
    }

    private static bool CanProbeExitedSession(HuyaChannelLineState state, StreamingSession session, DateTime now)
    {
        try { return state.CanProbeTimeoutExit(session.Process.ExitTime.ToUniversalTime(), now); }
        catch (InvalidOperationException) { return false; }
    }

    private async Task<HuyaProbeBatch> ProbeHuyaBatchAsync(HuyaExtractor extractor, string currentKey,
        HuyaLineCandidate[] candidates, bool requireBackup, bool verifyCurrentOnExit, CancellationToken token)
    {
        var results = new List<HuyaLineProbeResult>();
        bool acquired = false;
        try
        {
            await _huyaProbeSlots.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var probe = new HuyaLineProbe(_huyaProbeClient);
            foreach (var candidate in candidates)
            {
                var result = await probe.ProbeAsync(extractor, candidate, token).ConfigureAwait(false);
                results.Add(result);
                bool isCurrent = candidate.Key == currentKey;
                if (verifyCurrentOnExit && isCurrent && !HuyaProbeDecisionPolicy.IsQualityFailure(result))
                    break; // Healthy or unverifiable: rebuild this route without isolating it.
                if (HuyaProbeDecisionPolicy.CanEndProbe(result, isCurrent, requireBackup))
                    break;
            }
            return new(results, false, DateTime.UtcNow);
        }
        catch (OperationCanceledException) { return new(results, true, DateTime.UtcNow); }
        catch { return new(results, true, DateTime.UtcNow); }
        finally
        {
            if (acquired) _huyaProbeSlots.Release();
        }
    }

    private void CancelHuyaProbe(string channelId)
    {
        if (_huyaProbeJobs.TryRemove(channelId, out var job))
            try { job.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task ProcessHuyaProbesAsync(IReadOnlyList<ChannelConfig> channels, CancellationToken token)
    {
        foreach (var pair in _huyaProbeJobs.ToArray())
        {
            var job = pair.Value;
            if (!job.Task.IsCompleted) continue;
            if (!_huyaProbeJobs.TryRemove(new KeyValuePair<string, HuyaProbeJob>(pair.Key, job))) continue;
            try
            {
                var batch = await job.Task.ConfigureAwait(false);
                if (batch.Cancelled || job.Cancellation.IsCancellationRequested || batch.Results.Count == 0 ||
                    !IsFreshProbe(job.StartedAtUtc, batch.CompletedAtUtc, DateTime.UtcNow)) continue;
                ChannelConfig? channel = channels.FirstOrDefault(item => item.Enable && item.Id == pair.Key);
                lock (Globals.ConfigLock)
                {
                    var configured = Globals.Config.Channels.FirstOrDefault(item => item.Enable && item.Id == pair.Key);
                    channel = channel != null && configured != null ? SnapshotChannel(configured) : null;
                }
                if (channel == null || SourceFingerprint(channel) != job.Fingerprint ||
                    !_sessions.TryGetValue(pair.Key, out var session) || session.SessionId != job.SessionId ||
                    session.RouteGeneration != job.Generation ||
                    !_huyaLineStates.TryGetValue(pair.Key, out var state)) continue;
                if (!job.StartedForTimeoutExit && session.Process != null && SessionHasExited(session)) continue;

                bool stale;
                HuyaLineSwitch? routeSwitch = null;
                bool needsBackupProbe;
                lock (state)
                {
                    if (!state.IsCurrent(job.SessionId, job.Generation)) continue;
                    DateTime now = DateTime.UtcNow;
                    var output = ReadOutputProgress(channel.Id);
                    stale = IsOutputStale(output, session, now);
                    bool stalledLoss = IsSameLossStall(state, job, now, output);
                    bool finalLoss = state.HasSustainedFinalLoss(job.SessionId, job.Generation, now);
                    if (job.StartedForStalledLoss && !stalledLoss && !finalLoss)
                    {
                        LogHuyaEvent(channel.Id, "probe-retained", "reason=production-stall-cleared action=keep-current");
                        continue;
                    }
                    foreach (var result in batch.Results)
                    {
                        var line = job.Candidates.First(item => item.Key == result.LineKey);
                        LogHuyaEvent(channel.Id, "probe-result",
                            $"session={ShortSessionId(job.SessionId)} line={line} result={result.Category} samples={result.SampleCount} bytes={result.DownloadedBytes} ratio={result.DownloadMediaRatio.ToString("F3", CultureInfo.InvariantCulture)}");
                        if (HuyaProbeDecisionPolicy.IsQualityFailure(result))
                            state.RecordProbeFailure(result.LineKey, now);
                    }
                    bool stillFailing = stale || HasRecentTransportFailure(state, now);
                    var isolated = batch.Results.Where(item => state.IsLineIsolated(item.LineKey, now))
                        .Select(item => item.LineKey).ToHashSet(StringComparer.Ordinal);
                    var selected = job.StartedForTimeoutExit || finalLoss
                        ? HuyaProbeDecisionPolicy.SelectVerifiedBackup(job.CurrentLineKey, batch.Results, isolated)
                        : HuyaProbeDecisionPolicy.SelectAlternative(job.CurrentLineKey, batch.Results, stillFailing, isolated, stalledLoss);
                    if (selected != null) routeSwitch = new(selected.LineKey,
                        job.StartedForTimeoutExit ? HuyaSwitchEvidence.PlaylistTimeoutExit :
                        finalLoss ? HuyaSwitchEvidence.FinalSegmentLoss :
                        stalledLoss ? HuyaSwitchEvidence.StalledLoss : HuyaSwitchEvidence.ProbeQuality);
                    needsBackupProbe = !job.StartedForTimeoutExit && !job.StartedForStalledLoss && !job.StartedForFinalLoss &&
                        (stalledLoss || finalLoss) && batch.Results.Count == 1 &&
                        batch.Results[0].Success;
                    if (selected == null && batch.Results.Count == job.Candidates.Length &&
                        !batch.Results.Any(item => item.Success))
                        state.MarkAllCandidatesFailed(now);
                }
                if (routeSwitch != null)
                    await TryRecoverChannelAsync(channel, session, "huya-line-switch", token,
                        routeSwitch: routeSwitch, expectedJob: job);
                else if (job.StartedForTimeoutExit)
                    await TryRecoverChannelAsync(channel, session, "ffmpeg-exited", token);
                else if (needsBackupProbe)
                    TryScheduleHuyaProbe(channel, session, onlyForProductionLoss: true, followUpProbe: job);
                else if (stale && batch.Results.Any(item => item.Success))
                    await TryRecoverChannelAsync(channel, session, "manifest-stale", token);
                else
                    LogHuyaEvent(channel.Id, "probe-retained",
                        $"session={ShortSessionId(job.SessionId)} action=keep-current cancelled={batch.Cancelled}");
            }
            finally
            {
                _allHuyaProbeJobs.TryRemove(job.Id, out _);
                job.Cancellation.Dispose();
            }
        }
        // Config/deletion/idle cancellation can orphan a batch; it is still joined at shutdown.
        foreach (var pair in _allHuyaProbeJobs.ToArray())
        {
            if (!pair.Value.Task.IsCompleted || _huyaProbeJobs.Values.Contains(pair.Value)) continue;
            if (_allHuyaProbeJobs.TryRemove(pair.Key, out var job)) job.Cancellation.Dispose();
        }
    }

    private async Task<bool> TryRecoverChannelAsync(ChannelConfig channel, StreamingSession expectedSession,
        string reason, CancellationToken token, MediaFaultSignal? signal = null,
        HuyaLineSwitch? routeSwitch = null, HuyaProbeJob? expectedJob = null)
    {
        var startLock = _startupLocks.GetOrAdd(channel.Id, _ => new SemaphoreSlim(1, 1));
        await startLock.WaitAsync(token);
        try
        {
            if (_stopping || token.IsCancellationRequested ||
                !_sessions.TryGetValue(channel.Id, out var session) || !ReferenceEquals(session, expectedSession)) return false;
            ChannelConfig? live;
            lock (Globals.ConfigLock)
            {
                var configured = Globals.Config.Channels.FirstOrDefault(item => item.Enable && item.Id == channel.Id);
                if (configured != null && IsAutoSleepChannel(configured) &&
                    !HasDemand(channel.Id, Globals.Config.IdleTimeoutSeconds)) return false;
                live = configured == null ? null : SnapshotChannel(configured);
            }
            if (live == null || SourceFingerprint(live) != SourceFingerprint(channel)) return false;
            bool inputUnavailable = reason == "ffmpeg-exited" || (reason == "youtube-source-expired" && session.YouTubeSourceExpired);
            if (!inputUnavailable && routeSwitch?.Evidence != HuyaSwitchEvidence.PlaylistTimeoutExit &&
                session.Process != null && SessionHasExited(session)) return false;

            if (signal != null)
            {
                if (session.SessionId != signal.SessionId) return false;
                _recentMediaFaults.TryGetValue(channel.Id, out var recent);
                _pendingMediaRecoveries.TryGetValue(channel.Id, out var pending);
                var evaluation = MediaRecoveryPolicy.EvaluatePendingRecovery(pending?.Signal ?? signal,
                    pending?.LastSeenAtUtc ?? signal.OccurredAtUtc, recent ?? [],
                    pending?.OutputBaseline, ReadOutputProgress(channel.Id), session.CreatedAtUtc, DateTime.UtcNow);
                if (evaluation.Disposition != MediaRecoveryDisposition.Recover) return false;
                bool stalled = evaluation.Reason == "output-stalled";
                if (TryScheduleHuyaProbe(channel, session, forceStale: stalled, onlyForProductionLoss: !stalled)) return false;
            }
            else if (reason == "low-throughput")
            {
                if (session.YouTubePerformance == null || !_youtubeSources.TryGetValue(channel.Id, out var cached) ||
                    !cached.HasCheaperRendition(DateTime.UtcNow)) return false;
            }
            else if (routeSwitch == null && !inputUnavailable &&
                !IsOutputStale(ReadOutputProgress(channel.Id), session, DateTime.UtcNow)) return false;

            var budget = _automaticRecoveryBudgets.GetOrAdd(channel.Id, _ => new AutomaticRecoveryBudget());
            DateTime now = DateTime.UtcNow;
            DateTime retryAt;
            bool acquired;
            if (routeSwitch != null)
            {
                if (expectedJob == null || expectedJob.Cancellation.IsCancellationRequested ||
                    expectedJob.Fingerprint != SourceFingerprint(live) ||
                    !_huyaLineStates.TryGetValue(channel.Id, out var state)) return false;
                if (routeSwitch.Evidence == HuyaSwitchEvidence.PlaylistTimeoutExit &&
                    (!expectedJob.StartedForTimeoutExit || (!session.IsHuyaFlv && !await session.HasHuyaPlaylistTimeoutExitAsync(token)))) return false;
                lock (state)
                {
                    now = DateTime.UtcNow;
                    var output = ReadOutputProgress(channel.Id);
                    // Configuration/session, evidence age, dwell, budget and selection are
                    // one commit. A failed precondition must not consume a recovery action.
                    if (!state.IsCurrent(expectedJob.SessionId, expectedJob.Generation) ||
                        session.RouteGeneration != expectedJob.Generation ||
                        state.SourceFingerprint != expectedJob.Fingerprint ||
                        now - expectedJob.StartedAtUtc > TimeSpan.FromSeconds(30) ||
                        state.SelectedLineKey != expectedJob.CurrentLineKey ||
                        state.IsLineIsolated(routeSwitch.Key, now) || state.SelectedLineKey == routeSwitch.Key ||
                        (state.SelectedAtUtc.HasValue && now < state.SelectedAtUtc.Value.AddSeconds(HuyaChannelLineState.MinimumDwellSeconds)))
                        return false;
                    bool stillFailing = routeSwitch.Evidence switch
                    {
                        HuyaSwitchEvidence.PlaylistTimeoutExit => true,
                        HuyaSwitchEvidence.FinalSegmentLoss => state.HasSustainedFinalLoss(expectedJob.SessionId, expectedJob.Generation, now),
                        HuyaSwitchEvidence.StalledLoss => IsSameLossStall(state, expectedJob, now, output),
                        _ => IsOutputStale(output, session, now) || HasRecentTransportFailure(state, now)
                    };
                    if (!stillFailing) return false;
                    acquired = budget.TryAcquire(session.SessionId, now, out retryAt);
                    if (acquired)
                    {
                        state.TrySelectLine(expectedJob.SessionId, expectedJob.Generation, routeSwitch.Key, now);
                        if (routeSwitch.Evidence != HuyaSwitchEvidence.ProbeQuality) state.RecordProbeFailure(expectedJob.CurrentLineKey, now);
                    }
                }
            }
            else acquired = budget.TryAcquire(session.SessionId, now, out retryAt);
            if (!acquired)
            {
                // Remember the cooldown but never retain an unqualified stale alarm as a restart order.
                if (signal != null)
                {
                    _pendingMediaRecoveries.TryGetValue(channel.Id, out var previous);
                    _pendingMediaRecoveries[channel.Id] = new(previous?.Signal ?? signal, retryAt,
                        previous?.OutputBaseline ?? ReadOutputProgress(channel.Id),
                        previous?.LastSeenAtUtc ?? signal.OccurredAtUtc);
                    Globals.MarkContinuityRecoveryPending(channel.Id, signal.SessionId, retryAt);
                }
                Globals.UpdateStatus(channel.Id, "已检测到异常，自动恢复冷却中", ConsoleColor.Yellow);
                if (!_automaticRetryNotBefore.TryGetValue(channel.Id, out var previousRetry) || previousRetry != retryAt)
                    LogHuyaEvent(channel.Id, "recovery-deferred", $"reason={reason} session={ShortSessionId(session.SessionId)} retryAt={retryAt:O}");
                _automaticRetryNotBefore[channel.Id] = retryAt;
                return false;
            }
            _automaticRetryNotBefore[channel.Id] = budget.GetRetryAt("next-session", now);
            _pendingMediaRecoveries.TryRemove(channel.Id, out _);
            _recentMediaFaults.TryRemove(channel.Id, out _);
            Globals.ClearContinuityRecoveryPending(channel.Id, session.SessionId);
            CancelHuyaProbe(channel.Id);
            if (signal != null)
                await MediaDiagnostics.CaptureAsync(channel.Id, session, signal, token);
            Globals.MarkContinuityRecoveryStarted(channel.Id);
            if (session.IsYouTube)
                PrepareYouTubeRecovery(live, session, reason, signal, now);
            Globals.RecordRestart(channel.Id, reason);
            Globals.RecordError(channel.Id);
            LogHuyaEvent(channel.Id, "automatic-recovery",
                $"reason={reason} session={ShortSessionId(session.SessionId)} action={(routeSwitch == null ? "rebuild" : "switch-and-rebuild")}" +
                (routeSwitch?.Evidence switch
                {
                    HuyaSwitchEvidence.PlaylistTimeoutExit => session.IsHuyaFlv ? " evidence=flv-exit-current-failed" : " evidence=playlist-timeout-exit",
                    HuyaSwitchEvidence.FinalSegmentLoss => " evidence=sustained-final-segment-loss",
                    HuyaSwitchEvidence.StalledLoss => " evidence=segment-loss-and-stalled-output",
                    HuyaSwitchEvidence.ProbeQuality => " evidence=probe-quality-failure",
                    _ => ""
                }));
            Globals.UpdateState(channel.Id, ChannelState.Restarting);
            Globals.UpdateStatus(channel.Id, routeSwitch == null ? "检测到推流异常，正在自动恢复..." : "线路质量异常，正在切换已验证的备用线路...", ConsoleColor.Yellow);
            await StopSessionAsync(channel.Id);
            await ResetSourceStateAsync(live, token);
            var status = Globals.ChannelStatuses.FirstOrDefault(item => item.Id == channel.Id);
            if (status != null && !token.IsCancellationRequested)
                await StartSingleChannelGuardedAsync(live, status, token, SourceFingerprint(channel));
            return true;
        }
        finally { startLock.Release(); }
    }

    private static bool IsSameLossStall(HuyaChannelLineState state, HuyaProbeJob job, DateTime now, HlsOutputProgress? output) =>
        job.OutputAtStart is { } start && output != null && output.LastSequence == start.LastSequence &&
        state.HasStalledLossOutput(job.SessionId, job.Generation, now, output);

    private static bool HasRecentTransportFailure(HuyaChannelLineState state, DateTime now) =>
        state.LastTransportFailureAt >= now.AddSeconds(-HuyaChannelLineState.FailureWindowSeconds);

    internal static bool IsFreshProbe(DateTime startedAtUtc, DateTime completedAtUtc, DateTime now) =>
        startedAtUtc <= completedAtUtc && completedAtUtc <= now &&
        now - startedAtUtc <= TimeSpan.FromSeconds(30);

    private static readonly object HuyaLogLock = new();

    internal static void LogHuyaEvent(string channelId, string eventName, string details)
    {
        LogLifecycle(channelId, eventName, details);
        // Small, signature-free event trail survives FFmpeg log rotation and Windows tray mode.
        // Existing per-channel HLS diagnostics retention rules still apply to this directory.
        try
        {
            string directory = Path.GetFullPath(Path.Combine(Globals.HLS_FULL_PATH, channelId));
            string root = Path.GetFullPath(Globals.HLS_FULL_PATH) + Path.DirectorySeparatorChar;
            if (!directory.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !Directory.Exists(directory)) return;
            string path = Path.Combine(directory, "lifecycle.log");
            string safeDetails = details.Replace('\r', ' ').Replace('\n', ' ');
            if (safeDetails.Length > 1024) safeDetails = safeDetails[..1024];
            lock (HuyaLogLock)
            {
                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024)
                    File.Move(path, Path.Combine(directory, "lifecycle.previous.log"), overwrite: true);
                File.AppendAllText(path, $"{DateTime.UtcNow:O} event={SafeLogValue(eventName)} {safeDetails}{Environment.NewLine}");
            }
        }
        catch { /* Diagnostic I/O must not block or abort recovery. */ }
    }
}
