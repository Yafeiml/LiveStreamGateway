using System.Diagnostics;
using LiveStreamGateway;

// Owned by the upstream FFmpeg session. The normal muxer and its health/recovery checks keep
// their native output. Only a viewer already tuned to a different waiting-slate codec needs this.
internal sealed class PlaybackCompatibility
{
    private readonly object _gate = new();
    private Process? _encoder;
    private CancellationTokenSource? _pumpCancellation;
    private Task? _pump;
    private string? _playlist, _id;
    private PlaybackVideoCodec _codec;
    private DateTimeOffset _retryAfter;
    private bool _closed;

    internal string? Select(string? executable, string directory, string sourceSession, PlaybackVideoCodec input,
        PlaybackVideoCodec target, bool shortenGops, DateTimeOffset now, Action<string> log)
    {
        lock (_gate)
        {
            if (_closed || executable == null) return null;
            if (input == target && !shortenGops)
            {
                StopEncoder();
                return null;
            }
            if (_encoder != null)
            {
                if (!_encoder.HasExited && _codec == target) return _id;
                if (_encoder.HasExited)
                {
                    log($"action=exited exitCode={_encoder.ExitCode}");
                    _retryAfter = now.AddSeconds(10);
                }
                StopEncoder();
            }
            if (now < _retryAfter) return null;
            string id = Guid.NewGuid().ToString("N");
            string playlist = Path.Combine(directory, $"compat-{id}.m3u8");
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                WorkingDirectory = directory
            };
            foreach (var arg in Arguments(target, id)) info.ArgumentList.Add(arg);
            try
            {
                _encoder = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start.");
                _playlist = playlist;
                _codec = target;
                _id = id;
                _pumpCancellation = new();
                _pump = FeedSegmentsAsync(directory, sourceSession, _encoder.StandardInput.BaseStream, _pumpCancellation.Token);
                log($"action=started input={input} output={target} reason={(shortenGops ? "target-duration" : "codec")}");
                return id;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                StopEncoder();
                _retryAfter = now.AddSeconds(10);
                log($"action=start-failed error={ex.GetType().Name}");
                return null;
            }
        }
    }

    // Opening a live playlist with FFmpeg's file protocol holds a Windows handle which prevents
    // the upstream muxer from replacing stream.m3u8. Only .NET opens published files, with delete
    // sharing; the encoder receives the completed MPEG-TS payloads on its own private pipe.
    private static async Task FeedSegmentsAsync(string directory, string sourceSession, Stream pipe, CancellationToken token)
    {
        long? last = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                foreach (var part in PlaybackTimeline.ReadCompatibilityInput(directory, sourceSession, last))
                {
                    FileStream input;
                    try
                    {
                        input = new FileStream(Path.Combine(directory, part.File), FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    }
                    catch (FileNotFoundException) { continue; }
                    await using (input)
                        await input.CopyToAsync(pipe, 65536, token).ConfigureAwait(false);
                    last = part.Sequence;
                }
                await Task.Delay(250, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) { } // The encoder exited, or its source was removed.
        catch (UnauthorizedAccessException) { }
        finally { pipe.Dispose(); }
    }

    private static IEnumerable<string> Arguments(PlaybackVideoCodec target, string id)
    {
        // Each new encoder has distinct filenames for previously issued URLs.
        string[] video = target == PlaybackVideoCodec.Hevc
            ? ["-c:v", "libx265", "-x265-params", "pools=2:frame-threads=2:bframes=0:open-gop=0:log-level=error"]
            : ["-c:v", "libx264", "-tune", "zerolatency", "-sc_threshold", "0"];
        return [
            "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error",
            "-protocol_whitelist", "pipe", "-f", "mpegts", "-probesize", "2000000",
            "-analyzeduration", "1500000", "-threads", "2", "-i", "pipe:0",
            "-map", "0:v:0", "-map", "0:a:0?", ..video, "-threads:v", "2", "-preset", "veryfast",
            "-pix_fmt", "yuv420p", "-bf", "0", "-crf", "21", "-force_key_frames", "expr:gte(t,n_forced*3)",
            "-c:a", "copy", "-f", "hls", "-hls_time", "3", "-hls_list_size", "15", "-hls_start_number_source", "epoch",
            "-hls_segment_filename", $"segment_{id}_%010d.ts",
            "-hls_flags", "temp_file+discont_start+program_date_time", $"compat-{id}.m3u8"
        ];
    }

    internal void Release(bool close = false)
    {
        lock (_gate)
        {
            _closed |= close;
            StopEncoder();
        }
    }

    private void StopEncoder()
    {
        if (_encoder == null) return;
        try
        {
            _pumpCancellation?.Cancel();
            if (!_encoder.HasExited) _encoder.Kill(entireProcessTree: true);
            _encoder.WaitForExit();
        }
        catch (InvalidOperationException) { } // The process exited concurrently.
        finally
        {
            _pump?.GetAwaiter().GetResult();
            _pump = null;
            _pumpCancellation?.Dispose();
            _pumpCancellation = null;
            _encoder.Dispose();
            _encoder = null;
        }
        if (_playlist != null)
        {
            try { File.Delete(_playlist); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            _playlist = null;
        }
        _id = null;
    }
}
