/// <summary>One FFmpeg stderr reader owns this state. Read the verdict after the reader reaches EOF.</summary>
internal sealed class HuyaPlaylistExitEvidence
{
    private static readonly TimeSpan ReloadPairWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExitWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainTolerance = TimeSpan.FromSeconds(2);
    private DateTime? _httpTimeoutAt;
    private DateTime? _reloadAt;
    private DateTime? _expiredSkipAt;
    private DateTime? _demuxTimeoutAt;
    private DateTime? _outputWriteFailureAt;

    internal void Observe(string line, DateTime now)
    {
        // Separate FFmpeg's component prefix from its message. A signed URI or a TS
        // read error containing a similar substring is not a playlist timeout.
        int end = line.IndexOf("] ", StringComparison.Ordinal);
        if (end < 0)
        {
            // Older FFmpeg versions print this output API's failure without a component.
            if (line.StartsWith("av_interleaved_write_frame", StringComparison.Ordinal) &&
                IsOutputWriteFailure(line)) _outputWriteFailureAt = now;
            return;
        }
        var message = line.AsSpan(end + 2);
        if (line.StartsWith("[out#0/", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("[vost#0:", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("[aost#0:", StringComparison.OrdinalIgnoreCase))
        {
            if (IsOutputWriteFailure(message)) _outputWriteFailureAt = now;
            return;
        }
        if (line.StartsWith("[http @ ", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("[https @ ", StringComparison.OrdinalIgnoreCase))
        {
            const string readFailure = "Error reading HTTP response:";
            if (message.StartsWith(readFailure, StringComparison.OrdinalIgnoreCase))
                _httpTimeoutAt = IsTimeout(message[readFailure.Length..]) ? now : null;
            return;
        }

        if (!line.StartsWith("[in#0/hls @ ", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("[hls @ ", StringComparison.OrdinalIgnoreCase)) return;

        if (message.StartsWith("Failed to reload playlist ", StringComparison.OrdinalIgnoreCase))
        {
            _reloadAt = Within(_httpTimeoutAt, now, ReloadPairWindow) ? now : null;
            _httpTimeoutAt = null;
            _demuxTimeoutAt = null;
        }
        else if (message.StartsWith("skipping ", StringComparison.OrdinalIgnoreCase) &&
            StreamingSession.TryParseSegmentSkip(line, out _, out bool expired) && expired)
            _expiredSkipAt = now;
        else if (message.StartsWith("Failed to open segment ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Error when loading first segment", StringComparison.OrdinalIgnoreCase))
            _httpTimeoutAt = null; // This response timeout belongs to a fragment request.
        else if (message.StartsWith("Error during demuxing:", StringComparison.OrdinalIgnoreCase))
        {
            if (IsTimeout(message["Error during demuxing:".Length..])) _demuxTimeoutAt = now;
            else _reloadAt = null; // The terminal error had a different cause.
        }
    }

    internal bool MatchesExit(DateTime exitedAtUtc, int exitCode)
    {
        // The final unread pipe bytes may be classified just after the process exited.
        // Use its exit time, rather than the next manager tick, to age the incident.
        return !NearExit(_outputWriteFailureAt, exitedAtUtc) &&
            NearExit(_reloadAt, exitedAtUtc) && NearExit(_expiredSkipAt, exitedAtUtc) &&
            (exitCode != 0 || NearExit(_demuxTimeoutAt, exitedAtUtc));
    }

    private static bool IsOutputWriteFailure(ReadOnlySpan<char> message)
    {
        int separator = message.IndexOf(':');
        if (separator < 0) return false;
        var operation = message[..separator];
        if (operation is not ("Error submitting a packet to the muxer" or "Error writing trailer" or
            "Error closing file" or "Error muxing a packet" or "av_interleaved_write_frame" or
            "av_interleaved_write_frame()")) return false;

        // EOF, cancellation and generic muxer summaries can follow an upstream timeout.
        return message[(separator + 1)..].Trim() is "No space left on device" or "Disk quota exceeded" or
            "Read-only file system" or "Permission denied" or "File too large" or "Input/output error";
    }

    private static bool NearExit(DateTime? at, DateTime exit) =>
        at is DateTime time && time >= exit - ExitWindow && time <= exit + DrainTolerance;

    private static bool Within(DateTime? at, DateTime now, TimeSpan window) =>
        at is DateTime time && time <= now && now - time <= window;

    private static bool IsTimeout(ReadOnlySpan<char> error)
    {
        error = error.Trim();
        return error.Equals("Connection timed out", StringComparison.OrdinalIgnoreCase) ||
            error.Equals("Operation timed out", StringComparison.OrdinalIgnoreCase) ||
            error.Equals("Error number -138 occurred", StringComparison.OrdinalIgnoreCase) || // MinGW
            error.Equals("Error number -110 occurred", StringComparison.OrdinalIgnoreCase);   // Linux
    }
}
