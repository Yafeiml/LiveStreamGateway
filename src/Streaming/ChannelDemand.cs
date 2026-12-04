using System.Collections.Concurrent;
using System.Diagnostics;
using LiveStreamGateway;

public partial class StreamManagerService
{
    private const int UnconfirmedWakeSeconds = 50;
    private sealed class DemandStart
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal Task Work = Task.CompletedTask;
    }

    private readonly object _demandLock = new();
    private readonly Func<string, string?, Task<PlatformCookieStatus>> _verifyCookie;
    private readonly Dictionary<string, DemandStart> _demandStarts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _unconfirmedDemand = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (ChannelState State, string Message, ConsoleColor Color)> _sleepVerdicts = new(StringComparer.Ordinal);
    private bool _demandStopping;

    internal static bool IsAutoSleepChannel(ChannelConfig channel) => channel.AutoSleep ||
        string.Equals(Globals.Config.StreamingMode, "OnDemand", StringComparison.OrdinalIgnoreCase);

    private bool HasDemand(string id, int idleSeconds)
    {
        int timeout = idleSeconds > 0 ? idleSeconds : 300;
        if (_unconfirmedDemand.ContainsKey(id)) timeout = Math.Min(timeout, UnconfirmedWakeSeconds);
        return HasRecentClient(id, timeout);
    }

    private void RecordDemand(string id, bool prewarm = false)
    {
        lock (_demandLock)
        {
            var now = DateTime.UtcNow;
            if (prewarm)
                _unconfirmedDemand.TryRemove(id, out _);
            else if (!HasDemand(id, Globals.Config.IdleTimeoutSeconds))
                _unconfirmedDemand[id] = now;
            else if (_unconfirmedDemand.TryGetValue(id, out var first) && now - first >= TimeSpan.FromSeconds(2))
                _unconfirmedDemand.TryRemove(id, out _);
            Globals.LastClientAccessTime[id] = now;
        }
    }

    private void ForgetDemand(string id)
    {
        lock (_demandLock)
        {
            Globals.LastClientAccessTime.TryRemove(id, out _);
            _unconfirmedDemand.TryRemove(id, out _);
            _sleepVerdicts.TryRemove(id, out _);
        }
    }

    private async Task<string?> OpenDemandPlaybackAsync(string id, CancellationToken token, int graceMilliseconds)
    {
        token.ThrowIfCancellationRequested();
        long requestedAt = Stopwatch.GetTimestamp();
        var channel = GetEnabledChannel(id);
        if (channel == null) return null;
        RecordDemand(id);
        ChannelState state;
        lock (Globals.StatusLock)
        {
            var status = Globals.ChannelStatuses.Find(s => s.Id == id);
            if (status == null)
            {
                status = new ChannelStatus { Id = id, Name = channel.Name, State = ChannelState.Sleeping };
                Globals.ChannelStatuses.Add(status);
            }
            state = status.State;
            if (state == ChannelState.Sleeping && _sleepVerdicts.TryRemove(id, out var prior) &&
                ShouldDelaySourceRetry(id, prior.State))
            {
                status.Message = prior.Message;
                status.Color = prior.Color;
                Globals.UpdateState(id, prior.State);
                state = prior.State;
            }
        }

        // Only the request that started a sleeping channel can wait. Upstream discovery is
        // shared and survives an individual viewer cancelling or opening another connection.
        bool started = QueueDemandStart(id, state);
        bool firstWake = started && state == ChannelState.Sleeping && !HasPlaybackWindow(id);
        if (firstWake)
        {
            var grace = TimeSpan.FromMilliseconds(graceMilliseconds);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (GetEnabledChannel(id) != channel) return null;
                state = Globals.GetState(id);
                if (state is ChannelState.Offline or ChannelState.Ended or ChannelState.Error) break;
                if ((_sessions.ContainsKey(id) || HasPlaybackWindow(id)) &&
                    ReadPlaybackManifest(id, verifyOpening: true) is { } ready) return ready;
                var remaining = grace - Stopwatch.GetElapsedTime(requestedAt);
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, 50)), token);
            }
        }

        if (GetEnabledChannel(id) != channel) return null;
        string? manifest = state == ChannelState.Ended ? ReadEndedPlayback(id) :
            ReadPlaybackManifest(id, confirmedOffline: state == ChannelState.Offline,
                sourceError: state == ChannelState.Error, verifyOpening: firstWake,
                waking: state is ChannelState.Sleeping or ChannelState.Starting or ChannelState.Checking
                    or ChannelState.Disabled or ChannelState.Ready or ChannelState.Restarting);
        if (manifest == null && state == ChannelState.Streaming)
            manifest = ReadPlaybackManifest(id, waking: true);
        return manifest;
    }

    private bool QueueDemandStart(string id, ChannelState state)
    {
        if (_sessions.ContainsKey(id) || ShouldDelaySourceRetry(id, state) ||
            (_automaticRetryNotBefore.TryGetValue(id, out var retryAt) && retryAt > DateTime.UtcNow)) return false;
        lock (_demandLock)
        {
            if (_demandStopping || _demandStarts.ContainsKey(id)) return false;
            var job = new DemandStart();
            _demandStarts.Add(id, job);
            job.Work = Task.Run(async () =>
            {
                try
                {
                    var channel = GetEnabledChannel(id);
                    ChannelStatus? status;
                    lock (Globals.StatusLock) status = Globals.ChannelStatuses.Find(s => s.Id == id);
                    if (channel != null && status != null)
                    {
                        if (!job.Cancellation.IsCancellationRequested && IsAutoSleepChannel(channel))
                            _ = Globals.StartPlatformCookieCheck(channel.Platform, onWake: true, _verifyCookie);
                        await StartSingleChannelAsync(channel, status, job.Cancellation.Token);
                    }
                }
                catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested) { }
                catch (Exception)
                {
                    if (!job.Cancellation.IsCancellationRequested && GetEnabledChannel(id) is { } channel)
                        ReportSourceError(channel, "频道唤醒失败", incrementRetry: true);
                }
                finally
                {
                    bool cancelled;
                    lock (_demandLock)
                    {
                        cancelled = job.Cancellation.IsCancellationRequested;
                        _demandStarts.Remove(id);
                        job.Cancellation.Dispose();
                    }
                    if (cancelled) NotifyConfigChanged();
                }
            });
            return true;
        }
    }

    internal async ValueTask<bool> HandleDemandAsync(ChannelConfig channel, ChannelState state, bool hasSession,
        int idleSeconds, CancellationToken token)
    {
        if (!IsAutoSleepChannel(channel)) return false;
        if (!HasDemand(channel.Id, idleSeconds))
        {
            if (state != ChannelState.Sleeping || hasSession)
                await StopIdlePlaybackAsync(channel.Id, idleSeconds, token);
            return true;
        }
        if (hasSession) return false;
        QueueDemandStart(channel.Id, state);
        return true;
    }

    private Task CancelDemandStartAsync(string id)
    {
        lock (_demandLock)
        {
            if (!_demandStarts.TryGetValue(id, out var job)) return Task.CompletedTask;
            job.Cancellation.Cancel();
            return job.Work;
        }
    }

    private Task StopDemandStartsAsync()
    {
        lock (_demandLock)
        {
            _demandStopping = true;
            foreach (var job in _demandStarts.Values) job.Cancellation.Cancel();
            return Task.WhenAll(_demandStarts.Values.Select(job => job.Work));
        }
    }

    private async Task CheckActivePlatformCookiesAsync()
    {
        string[] platforms;
        lock (Globals.ConfigLock)
            platforms = Globals.Config.Channels.Where(c => c.Enable &&
                    (!IsAutoSleepChannel(c) || HasDemand(c.Id, Globals.Config.IdleTimeoutSeconds)))
                .Select(c => c.Platform).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string platform in platforms)
            await Globals.StartPlatformCookieCheck(platform, onWake: false, _verifyCookie)!;
    }
}
