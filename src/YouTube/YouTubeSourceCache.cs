namespace LiveStreamGateway;

// One entry per configured channel. Source selection and recovery run under its startup lock.
// Keep only original upstream renditions: prepared loopback URLs belong to one FFmpeg process.
internal sealed class YouTubeSourceCache(string fingerprint)
{
    internal string Fingerprint { get; } = fingerprint;
    private YouTubeLiveSource? _root, _selected;
    private DateTime? _previousRecovery;
    private sealed record PreviousRendition(string Broadcast, string From, bool Copy, bool CanStep, string? Message);
    private PreviousRendition? _expiredRung;
    private string? _renewalReason;
    private (string From, string To, string Reason)? _change;
    private volatile string? _fallbackMessage;
    internal string? FallbackMessage => _fallbackMessage;

    internal (string From, string To, string Reason)? TakeChange()
    {
        var change = _change;
        _change = null;
        return change;
    }

    internal bool IsFresh(DateTime now) => _root != null && _selected != null &&
        now >= _root.ResolvedAtUtc && now - _root.ResolvedAtUtc < TimeSpan.FromHours(4) &&
        !IsExpired(_selected.Video.Url, now) && !IsExpired(_selected.Audio?.Url, now);

    private static bool IsExpired(string? url, DateTime now)
    {
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var expiry = System.Web.HttpUtility.ParseQueryString(uri.Query)["expire"];
        if (expiry == null)
        {
            var path = uri.AbsolutePath.Split('/');
            int index = Array.IndexOf(path, "expire");
            if (index >= 0 && index + 1 < path.Length) expiry = path[index + 1];
        }
        return long.TryParse(expiry, out long seconds) && seconds <= new DateTimeOffset(now).ToUnixTimeSeconds();
    }

    internal async Task<YouTubeLiveSource> OpenAsync(DateTime now, Func<Task<YouTubeLiveSource>> resolve,
        Func<YouTubeLiveSource, bool, Task<YouTubeLiveSource>> prepare, CancellationToken token)
    {
        ReleaseExpired(now);
        if (IsFresh(now))
        {
            try
            {
                var available = await prepare(_selected!, true);
                SelectPrepared(available);
                return available with { Reused = true };
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is IOException or HttpRequestException or InvalidOperationException or OperationCanceledException)
            {
                // Failed cached input: discard all renditions signed together and resolve once.
                InvalidateUrls(now);
            }
        }
        var previous = _expiredRung;
        var reason = _renewalReason;
        Clear();
        token.ThrowIfCancellationRequested();
        var source = await resolve();
        _root = source;
        _selected = source;
        if (previous is { } rung && rung.Broadcast == source.BroadcastId && (reason != null || rung.Message != null))
        {
            // The live channel may now point to another event. Carry a performance decision
            // across signature renewal only for this exact broadcast and measured rung.
            var measured = source.Alternates.Prepend(source).FirstOrDefault(s => s.Quality == rung.From &&
                YouTubeFfmpeg.CanCopyVideo(s.Video.Codec) == rung.Copy);
            if (measured != null)
            {
                _selected = measured;
                _fallbackMessage = rung.Message;
                if (reason != null && NextRendition(source.ResolvedAtUtc) is { } next) StepDown(next, reason);
            }
        }
        try
        {
            var fresh = await prepare(_selected, false);
            SelectPrepared(fresh);
            return fresh;
        }
        catch
        {
            Clear();
            throw;
        }
    }

    private void SelectPrepared(YouTubeLiveSource source)
    {
        if (_selected?.Video != source.Video) _previousRecovery = null;
        _selected = source with { FragmentInput = null, Reused = false };
    }

    internal void Clear()
    {
        _root = _selected = null;
        _fallbackMessage = null;
        _previousRecovery = null;
        _expiredRung = null;
        _renewalReason = null;
        _change = null;
    }

    internal void ReleaseExpired(DateTime now)
    {
        if (_root != null && !IsFresh(now)) InvalidateUrls(now);
    }

    internal void InvalidateUrls(DateTime now)
    {
        if (_root?.BroadcastId is string broadcast && _selected != null)
            _expiredRung = new(broadcast, _selected.Quality, YouTubeFfmpeg.CanCopyVideo(_selected.Video.Codec),
                NextRendition(now, ignoreExpiration: true) != null, _fallbackMessage);
        _root = _selected = null;
    }

    internal bool HasCheaperRendition(DateTime now) => _expiredRung?.CanStep == true || NextRendition(now) != null;

    private YouTubeLiveSource? NextRendition(DateTime now, bool ignoreExpiration = false)
    {
        if (_selected == null || (!ignoreExpiration && !IsFresh(now)) || YouTubeFfmpeg.CanCopyVideo(_selected.Video.Codec)) return null;
        var current = _selected.Video;
        var options = _root!.Alternates.Where(s =>
            (ignoreExpiration || (!IsExpired(s.Video.Url, now) && !IsExpired(s.Audio?.Url, now))) &&
            (s.Video.Height < current.Height || (s.Video.Height == current.Height &&
                (Math.Round(s.Video.Fps) < Math.Round(current.Fps) ||
                (Math.Round(s.Video.Fps) == Math.Round(current.Fps) && YouTubeFfmpeg.CanCopyVideo(s.Video.Codec))))));
        return options.FirstOrDefault(s => YouTubeFfmpeg.CanCopyVideo(s.Video.Codec))
            ?? options.FirstOrDefault(s => s.Video.Height < current.Height) ?? options.FirstOrDefault();
    }

    internal (string From, string To, string Reason)? RecordRecovery(DateTime now, string reason)
    {
        ReleaseExpired(now);
        var next = NextRendition(now);
        if (next == null && _expiredRung?.CanStep != true) return null;
        if (reason != "low-throughput")
        {
            if (reason is not ("segment-skip" or "large-timestamp-discontinuity"))
            {
                _previousRecovery = null;
                return null;
            }
            var previous = _previousRecovery;
            _previousRecovery = now;
            if (previous == null || previous > now || now - previous > TimeSpan.FromMinutes(10)) return null;
        }
        if (next == null)
        {
            _renewalReason = reason;
            return null;
        }
        return StepDown(next, reason);
    }

    private (string From, string To, string Reason)? StepDown(YouTubeLiveSource next, string reason)
    {
        string from = _selected!.Quality;
        _selected = next;
        _previousRecovery = null;
        string detail = reason == "low-throughput" ? "出片速度低于实时" : "重复跳片或时间戳跳变";
        var displayQuality = next.Quality.Replace("2160p", "4K", StringComparison.OrdinalIgnoreCase);
        _fallbackMessage = $"{detail}，已切换至 {displayQuality}";
        return _change = (from, next.Quality, reason);
    }
}
