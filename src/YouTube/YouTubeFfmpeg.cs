using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LiveStreamGateway;

internal static class YouTubeFfmpeg
{
    private readonly record struct EncoderProbe(string Path, long Modified, int Width, int Height, double Fps);
    private static readonly ConcurrentDictionary<EncoderProbe, Lazy<string?>> Encoders = new();

    internal static void WarmUp(string ffmpegPath, YouTubeLiveSource source)
    {
        FindHardwareEncoder(ffmpegPath, source.Video);
    }

    internal static string[] BuildMediaArguments(YouTubeLiveSource source, string? ffmpegPath = null)
    {
        List<string> args = [];
        AddInput(args, source.Video);
        bool sharedInput = source.Audio == null || (source.Audio.Url == source.Video.Url &&
            source.Video.UserAgent == source.Audio.UserAgent && source.Video.Referer == source.Audio.Referer);
        if (!sharedInput) AddInput(args, source.Audio!);
        string videoMap = source.Video.RepresentationId is { } v ? $"0:v:m:id:{v}" : "0:v:0";
        int audioIndex = sharedInput ? 0 : 1;
        string audioMap = source.Audio?.RepresentationId is { } a ? $"{audioIndex}:a:m:id:{a}" : $"{audioIndex}:a:0";
        args.AddRange(["-map", videoMap, "-map", audioMap]);
        if (CanCopyVideo(source.Video.Codec))
            args.AddRange(["-c:v", "copy"]);
        else
        {
            if (FindHardwareEncoder(ffmpegPath, source.Video) is { } encoder)
                args.AddRange(HardwareEncodingArguments(encoder, source.Video.Height, source.Video.Fps));
            else
                args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-pix_fmt", "yuv420p",
                    "-force_key_frames", "expr:gte(t,n_forced*3)"]);
            // Standalone WebM fragments can have a coarse time base; the HLS demuxer
            // may guess an unrelated frame rate for the concatenated live timeline.
            if (IsLocalFragmentInput(source.Video) && source.Video.Fps is >= 1 and <= 120)
                args.AddRange(["-r", FrameRate(source.Video.Fps)]);
        }

        string? audioCodec = source.Audio?.Codec ?? source.Video.AudioCodec;
        if (audioCodec?.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) == true || audioCodec == "aac")
            args.AddRange(["-c:a", "copy"]);
        else
            args.AddRange(["-c:a", "aac", "-b:a", "160k"]);
        return args.ToArray();
    }

    internal static bool CanCopyVideo(string codec) =>
        codec.StartsWith("avc", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("hvc", StringComparison.OrdinalIgnoreCase)
        || codec.StartsWith("hev", StringComparison.OrdinalIgnoreCase) || codec is "h264" or "h265";

    private static string FrameRate(double fps)
    {
        int nominal = (int)Math.Round(fps);
        return fps != nominal && Math.Abs(fps - nominal * 1000 / 1001d) < 0.002
            ? FormattableString.Invariant($"{nominal * 1000}/1001")
            : fps.ToString("0.###", CultureInfo.InvariantCulture);
    }

    internal static bool CanProbeHardwareEncoder(YouTubeTrack video) =>
        !CanCopyVideo(video.Codec) && video.Width is >= 1 and <= 4096 &&
        video.Height is >= 360 and <= 2160 && video.Fps is >= 1 and <= 120;

    private static string? FindHardwareEncoder(string? ffmpegPath, YouTubeTrack video)
    {
        if (!CanProbeHardwareEncoder(video) || !File.Exists(ffmpegPath)) return null;
        var key = new EncoderProbe(ffmpegPath, File.GetLastWriteTimeUtc(ffmpegPath).Ticks,
            video.Width, video.Height, video.Fps);
        return Encoders.GetOrAdd(key, static k => new(() => ProbeEncoders(k))).Value;
    }

    private static string? ProbeEncoders(EncoderProbe key)
    {
        // A compiled-in encoder can lack a device, a driver, or support for the requested frame size.
        string[] candidates = OperatingSystem.IsMacOS() ? ["h264_videotoolbox"] : ["h264_amf", "h264_nvenc", "h264_qsv"];
        foreach (string encoder in candidates)
        {
            string input = FormattableString.Invariant($"color=s={key.Width}x{key.Height}:r={FrameRate(key.Fps)}");
            if (CanEncode(key.Path, ["-loglevel", "quiet", "-abort_on", "empty_output", "-f", "lavfi", "-i", input,
                "-frames:v", "8", .. HardwareEncodingArguments(encoder, key.Height, key.Fps), "-f", "null", "-"]))
                return encoder;
        }
        return null;
    }

    internal static string[] HardwareEncodingArguments(string encoder, int height, double fps)
    {
        string[] options = encoder switch
        {
            "h264_amf" => ["-usage", "transcoding", "-quality", "speed", "-forced_idr", "1"],
            "h264_nvenc" => ["-preset", "p3", "-forced-idr", "1"],
            "h264_qsv" => ["-preset", "veryfast", "-forced_idr", "1"],
            "h264_videotoolbox" => ["-realtime", "1", "-allow_sw", "0"],
            _ => throw new ArgumentOutOfRangeException(nameof(encoder))
        };
        var (level, bitrate, maxrate, buffer) = height switch
        {
            > 1440 => ("52", "24M", "36M", "48M"),
            > 1080 => ("51", "12M", "18M", "24M"),
            > 720 when fps > 30 => ("42", "8M", "12M", "16M"),
            > 720 => ("41", "6M", "9M", "12M"),
            _ => ("41", "4500k", "6500k", "9M")
        };
        return ["-c:v", encoder, .. options, "-profile:v", "high", "-level:v", level, "-pix_fmt", "nv12", "-b:v", bitrate, "-maxrate", maxrate, "-bufsize", buffer,
            "-g", Math.Round(fps * 3).ToString(CultureInfo.InvariantCulture), "-force_key_frames", "expr:gte(t,n_forced*3)"];
    }

    private static bool IsLocalFragmentInput(YouTubeTrack track) =>
        track.LiveFragments && Uri.TryCreate(track.Url, UriKind.Absolute, out var uri) && uri.Scheme == "http" && uri.IsLoopback;

    private static bool CanEncode(string ffmpegPath, string[] arguments)
    {
        var psi = new ProcessStartInfo(ffmpegPath) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-hide_banner");
        foreach (string arg in arguments) psi.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(psi);
            if (process == null) return false;
            if (!process.WaitForExit(3000))
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(1000);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException) { return false; }
    }

    private static void AddInput(List<string> args, YouTubeTrack track)
    {
        args.AddRange(["-fflags", "+genpts+discardcorrupt", "-err_detect", "ignore_err"]);
        // Local and upstream HLS/DASH inputs have intentional segment EOFs.
        // The demuxer requests the next segment; HTTP reconnect can replay the last one.
        args.AddRange(["-rw_timeout", "15000000"]);
        if (track.UserAgent != null) args.AddRange(["-user_agent", track.UserAgent]);
        if (track.Referer != null) args.AddRange(["-referer", track.Referer]);
        if (IsLocalFragmentInput(track)) args.AddRange(["-live_start_index", "0"]);
        args.AddRange(["-i", track.Url]);
    }

    internal static bool IsAccessDeniedDiagnostic(string diagnostic) =>
        diagnostic.StartsWith("YouTube 上游 HTTP 401：", StringComparison.Ordinal) ||
        diagnostic.StartsWith("YouTube 上游 HTTP 403：", StringComparison.Ordinal) ||
        diagnostic.StartsWith("YouTube 上游 HTTP 410：", StringComparison.Ordinal);

    internal static string? SafeDiagnostic(string line)
    {
        const string resyncNotice = "Seek to desired resync point failed. Seeking to earliest point available instead.";
        var trimmed = line.Trim();
        if (trimmed.EndsWith(resyncNotice, StringComparison.Ordinal) &&
            Regex.IsMatch(trimmed[..^resyncNotice.Length], @"\A(?:\[[^\]\r\n]+\]\s*)*\z"))
            return null;

        const RegexOptions ignoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var http = Regex.Match(line, @"\b(?:HTTP(?:/\d(?:\.\d)?)?(?: error)?|Server returned)\s+([45][0-9]{2})\b", ignoreCase);
        string category;
        if (http.Success) category = $"YouTube 上游 HTTP {http.Groups[1].Value}";
        else if (Regex.IsMatch(line, @"timed out|timeout", ignoreCase)) category = "YouTube 上游请求超时";
        else if (Regex.IsMatch(line, @"no space left|disk (?:is )?full", ignoreCase)) category = "YouTube 磁盘空间不足";
        else if (Regex.IsMatch(line, @"connection (?:reset|refused|closed)|broken pipe|TLS (?:handshake|error)|SSL (?:handshake|error)|certificate verification failed", ignoreCase))
            category = "YouTube 上游连接失败";
        else if (Regex.IsMatch(line, @"error|fail|invalid|corrupt|non.monoton|could not|cannot|not found|discontinuity|premature (?:end|eof)", ignoreCase))
            category = Regex.IsMatch(line, @"encod|h264_(?:nvenc|amf|qsv|videotoolbox)|libx264", ignoreCase)
                ? "YouTube 兼容编码失败" : "YouTube FFmpeg 媒体处理异常";
        else return null;

        string detail = Regex.Replace(line, @"[\s\p{Cc}\p{Cf}]+", " ").Trim();
        detail = Regex.Replace(detail, @"(?:https?://|https?%3a%2f%2f|/videoplayback[?/])\S+", "<url>", ignoreCase);
        // A single Cookie/Authorization field can contain several space-separated secrets.
        // Drop the remainder from the first credential, including signed relative paths.
        const string credential = """
            \b(?:
                (?:(?:set[-_])?cookies?|(?:proxy-)?authorization|bearer)\b
              | [\w.-]+["']?\s*(?:=|%3d)
              | (?:[\w.-]+[-_.])?(?:headers?|sig|lsig|signature|ip|key|token|auth|pot|spc|secret)["']?\s*(?:[:/]|%2f)
            ).*
            """;
        detail = Regex.Replace(detail, credential, "<redacted>", ignoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking);
        // Include compressed IPv6, scoped addresses and IPv4-mapped IPv6.
        detail = Regex.Replace(detail, @"(?:[a-f0-9]{0,4}:){2,}[a-f0-9:.]*(?:%[\w.-]+)?|(?:[0-9]{1,3}\.){3}[0-9]{1,3}",
            "<ip>", ignoreCase | RegexOptions.NonBacktracking);
        string message = $"{category}：{detail}";
        return message.Length <= 180 ? message : message[..179] + "…";
    }
}

// Bound to one FFmpeg session. Read an already-published local TS, never the requested format or upstream URL.
internal sealed class OutputQualityProbe
{
    private readonly object _gate = new();
    private Task _active = Task.CompletedTask;
    private DateTime _nextCheck;
    private string? _quality;
    private bool _closed;

    internal string? Read(string ffmpeg, string directory, string sessionId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_closed && !ct.IsCancellationRequested && _active.IsCompleted && DateTime.UtcNow >= _nextCheck)
            {
                _nextCheck = DateTime.UtcNow.AddSeconds(5);
                _active = Task.Run(() => ProbeAsync(ffmpeg, directory, sessionId, ct));
            }
            return _quality;
        }
    }

    internal Task Close()
    {
        lock (_gate) { _closed = true; return _active; }
    }

    private async Task ProbeAsync(string ffmpeg, string directory, string sessionId, CancellationToken ct)
    {
        try
        {
            var segments = PlaybackTimeline.ReadCompatibilityInput(directory, sessionId, null);
            if (segments.Length == 0) return;
            var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            string path = Path.Combine(directory, segments[^1].File);
            foreach (string arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "info", "-f", "mpegts", "-i", path,
                "-map", "0:v:0", "-frames:v", "1", "-c", "copy", "-f", "null", "-" })
                psi.ArgumentList.Add(arg);
            ct.ThrowIfCancellationRequested();
            using var proc = Process.Start(psi);
            if (proc == null) return;
            var stderr = proc.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try { await proc.WaitForExitAsync(timeout.Token); }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    await proc.WaitForExitAsync();
                }
            }
            string diagnostic = await stderr;
            var quality = proc.ExitCode == 0 ? ParseVideo(diagnostic) : null;
            lock (_gate)
            {
                _quality = quality;
                _nextCheck = DateTime.UtcNow.AddSeconds(quality == null ? 5 : 60);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException
            or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    internal static string? ParseVideo(string probe)
    {
        var matched = Regex.Match(probe, @"(?m)^\s*Stream #\d+:\d+[^\r\n]*?Video:[^\r\n]*?,\s*(?<width>[1-9]\d{1,4})x(?<height>[1-9]\d{1,4})\b[^\r\n]*?,\s*(?<fps>\d+(?:\.\d+)?) fps\b");
        if (!matched.Success || !double.TryParse(matched.Groups["fps"].Value, CultureInfo.InvariantCulture, out double fps) || fps <= 0)
            return null;
        return matched.Groups["height"].Value + "p" + (fps > 30.5 ? Math.Round(fps).ToString(CultureInfo.InvariantCulture) : "");
    }
}
