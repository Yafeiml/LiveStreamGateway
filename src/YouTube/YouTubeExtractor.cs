using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace LiveStreamGateway;

internal sealed record YouTubeTrack(string Url, string? UserAgent, string? Referer,
    string Codec, int Width, int Height, double Fps, string? AudioCodec, string? RepresentationId = null,
    bool LiveFragments = false);

internal sealed record YouTubeLiveSource(YouTubeTrack Video, YouTubeTrack? Audio,
    string[] AvailableQualities, string Quality, string? Title)
{
    internal YouTubeLiveSource? Fallback { get; init; }
    internal YouTubeLiveInput? FragmentInput { get; init; }
    internal DateTime ResolvedAtUtc { get; init; } = DateTime.UtcNow;
    internal string? BroadcastId { get; init; }
    internal IReadOnlyList<YouTubeLiveSource> Alternates { get; init; } = [];
    internal bool Reused { get; init; }
}

internal static class YouTubeExtractor
{
    internal const int MaxCookieBytes = 256 * 1024;
    private const string WatchUrl = "https://www.youtube.com/watch?v=";
    private const string Ended = "Not Live (未开播)：YouTube 直播已结束。";
    private const string Upcoming = "Not Live (未开播)：YouTube 直播已预约。";
    private const string ChannelOffline = "Not Live (未开播)：YouTube 频道当前未开播。";
    internal const string BotCheck = "YouTube Bot Check：YouTube 触发人机验证，请更换干净代理节点或更新 YouTube Cookie。";
    private static readonly StreamListings SharedListings = new();

    internal static bool TryGetVideoId(string? url, out string id)
    {
        if (TryNormalizeUrl(url, out _, out id, out bool channel) && !channel) return true;
        id = "";
        return false;
    }

    internal static bool TryNormalizeUrl(string? url, out string cleanUrl, out string sourceId, out bool isChannel)
    {
        cleanUrl = sourceId = "";
        isChannel = false;
        if (string.IsNullOrEmpty(url) || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '<' or '>' or '"')
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsDefaultPort) return false;
        // Read the original path: Uri.AbsolutePath normalizes traversal and backslashes before validation.
        var match = Regex.Match(url, @"\Ahttps?://(?:(?:www\.|m\.)?youtube\.com|(?:www\.)?youtu\.be)(?::[0-9]+)?(?<path>/[^?#]*)(?:[?#].*)?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return false;
        var path = match.Groups["path"].Value;
        if (path.EndsWith('/')) path = path[..^1];
        var parts = path.Split('/');
        string? value = null;
        if (uri.Host is "youtu.be" or "www.youtu.be" && parts.Length == 2)
            value = parts[1];
        else if (uri.Host is "youtube.com" or "www.youtube.com" or "m.youtube.com")
        {
            if (path == "/watch") value = HttpUtility.ParseQueryString(uri.Query)["v"];
            else if (parts.Length == 3 && parts[1] is "live" or "embed") value = parts[2];
            else
            {
                bool handle = parts.Length >= 2 && parts[1].StartsWith('@');
                int baseLength = handle ? 2 : 3;
                if (parts.Length != baseLength && !(parts.Length == baseLength + 1 && parts[^1] is "live" or "streams")) return false;
                if (!handle && parts[1] is not ("channel" or "c" or "user")) return false;
                string slug = Uri.UnescapeDataString(handle ? parts[1][1..] : parts[2]);
                if (parts[1] == "channel" ? !Regex.IsMatch(slug, @"\AUC[A-Za-z0-9_-]{22}\z")
                    : !Regex.IsMatch(slug, @"\A(?=[\p{L}\p{N}\p{M}._·-]*[\p{L}\p{N}])[\p{L}\p{N}\p{M}._·-]{1,100}\z")) return false;
                sourceId = handle ? "@" + slug : slug;
                string channelPath = (handle ? "@" : parts[1] + "/") + Uri.EscapeDataString(slug);
                cleanUrl = "https://www.youtube.com/" + channelPath + "/live";
                isChannel = true;
                return true;
            }
        }
        if (!IsVideoId(value)) return false;
        sourceId = value!;
        cleanUrl = WatchUrl + sourceId;
        return true;
    }

    private static bool IsVideoId(string? value) => value != null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{11}\z");

    internal static string SuggestedChannelId(string cleanUrl, string sourceId, bool isChannel, string? titleFilter)
    {
        if (!isChannel) return "youtube_" + sourceId;
        string name = Regex.Replace(sourceId.TrimStart('@'), @"[^a-zA-Z0-9_-]+", "_").Trim('_');
        var key = Encoding.UTF8.GetBytes(cleanUrl + "\n" + titleFilter?.Trim().ToUpperInvariant());
        string suffix = Convert.ToHexString(SHA256.HashData(key).AsSpan(0, 8)).ToLowerInvariant();
        return $"youtube_{(name.Length > 0 ? name[..Math.Min(32, name.Length)] : "channel")}_{suffix}";
    }

    internal static bool TryNormalizeCookies(string? input, out string normalized, out string error)
    {
        normalized = "";
        error = "请粘贴 YouTube 请求中的单行 Cookie，或选择只包含 youtube.com 的 Netscape cookies.txt 文件。";
        if (string.IsNullOrWhiteSpace(input) || Encoding.UTF8.GetByteCount(input) > MaxCookieBytes) return false;
        input = input.TrimStart('\uFEFF');
        var jar = new StringBuilder("# Netscape HTTP Cookie File\n");
        bool valid = input.Contains('\t') ? AppendNetscapeCookies(input, jar) : AppendRequestCookies(input, jar);
        if (!valid) return false;
        string result = jar.ToString();
        if (Encoding.UTF8.GetByteCount(result) > MaxCookieBytes) return false;
        normalized = result;
        error = "";
        return true;
    }

    private static bool AppendRequestCookies(string input, StringBuilder jar)
    {
        string line = input.Trim(' ', '\r', '\n');
        if (line.Any(char.IsControl)) return false;
        if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) line = line["Cookie:".Length..].TrimStart(' ');
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (string part in line.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string pair = part.Trim(' ');
            int equals = pair.IndexOf('=');
            if (equals <= 0) return false;
            string name = pair[..equals];
            string value = pair[(equals + 1)..];
            if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c)) ||
                value.Any(c => c is < '!' or > '~')) return false;
            // Overlapping paths can send the same name twice, most specific first.
            // A pasted request header has no domain metadata. Keep it on HTTPS YouTube subdomains.
            if (names.Add(name))
                jar.Append(".youtube.com\tTRUE\t/\tTRUE\t0\t").Append(name).Append('\t').Append(value).Append('\n');
        }
        return names.Count > 0;
    }

    private static bool AppendNetscapeCookies(string input, StringBuilder jar)
    {
        int count = 0;
        using var reader = new StringReader(input);
        while (reader.ReadLine() is { } row)
        {
            if (string.IsNullOrWhiteSpace(row)) continue;
            bool httpOnly = row.StartsWith("#HttpOnly_", StringComparison.Ordinal);
            if (!httpOnly && row.StartsWith('#')) continue;
            string[] fields = (httpOnly ? row[10..] : row).Split('\t');
            if (fields.Length != 7 || fields.Any(field => field.Any(char.IsControl))) return false;
            string domain = fields[0].TrimStart('.');
            if (!Regex.IsMatch(domain, @"\A(?:[a-zA-Z0-9-]+\.)*youtube\.com\z", RegexOptions.IgnoreCase)
                || fields[1] is not ("TRUE" or "FALSE") || fields[3] is not ("TRUE" or "FALSE")
                || !fields[2].StartsWith('/') || fields[5].Length == 0
                || (fields[4].Length > 0 && (!long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out _)))) return false;
            fields[0] = (fields[1] == "TRUE" ? "." : "") + domain.ToLowerInvariant();
            fields[3] = "TRUE";
            if (httpOnly) jar.Append("#HttpOnly_");
            jar.AppendJoin('\t', fields).Append('\n');
            count++;
        }
        return count > 0;
    }

    internal static async Task<YouTubeLiveSource> ResolveAsync(string url, string? quality, string? cookieJar,
        CancellationToken token = default, string? titleFilter = null)
    {
        if (!TryNormalizeUrl(url, out string cleanUrl, out _, out bool isChannel))
            throw new InvalidOperationException("请输入有效的 YouTube 直播或频道地址。");
        string normalized = "";
        if (!string.IsNullOrWhiteSpace(cookieJar) && !TryNormalizeCookies(cookieJar, out normalized, out string error))
            throw new InvalidOperationException(error);

        string executable = Locate("yt-dlp", "LIVESTREAMGATEWAY_YTDLP_PATH");
        string deno = Locate("deno", "LIVESTREAMGATEWAY_DENO_PATH");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(isChannel ? 70 : 40));
        try
        {
            Task<Metadata> Read(string target, bool flat, CancellationToken ct) =>
                ReadMetadataAsync(executable, deno, normalized, target, flat, ct);
            if (isChannel)
            {
                var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
                return await ResolveChannelAsync(cleanUrl, quality, titleFilter, Read, timeout.Token, SharedListings, fingerprint);
            }
            using var document = await Read(cleanUrl, false, timeout.Token);
            return ChooseSource(document.RootElement, quality, document.Diagnostic);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("YouTube 解析超时，请稍后重试。");
        }
        catch (Win32Exception) { throw new InvalidOperationException("未能启动 yt-dlp，请检查安装包中的解析工具。"); }
        catch (JsonException) { throw new InvalidOperationException("YouTube 解析响应异常。"); }
        catch (IOException) { throw new InvalidOperationException("YouTube 解析工具的本地文件或管道不可用。"); }
        catch (UnauthorizedAccessException) { throw new InvalidOperationException("缺少运行 YouTube 解析工具所需的本地权限。"); }
    }

    internal sealed class Metadata(JsonDocument document, string diagnostic = "") : IDisposable
    {
        internal JsonElement RootElement => document.RootElement;
        internal string Diagnostic { get; } = diagnostic;
        public void Dispose() => document.Dispose();
    }

    private static async Task<Metadata> ReadMetadataAsync(string executable, string deno, string cookies,
        string url, bool flatPlaylist, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (cookies.Length == 0) return await RunYtDlpAsync(executable, deno, null, url, flatPlaylist, ct);
        // Each process owns its input jar, including a shared listing fetch whose first waiter may leave.
        string directory = CreateCookieDirectory();
        try
        {
            string path = Path.Combine(directory, "cookies.txt");
            await File.WriteAllTextAsync(path, cookies, new UTF8Encoding(false), ct);
            return await RunYtDlpAsync(executable, deno, path, url, flatPlaylist, ct);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task<Metadata> RunYtDlpAsync(string executable, string deno, string? cookiePath,
        string url, bool flatPlaylist, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "--ignore-config", "--no-plugin-dirs", "--no-cache-dir", "--no-progress",
            "--encoding", "utf-8", "--socket-timeout", "10", "--extractor-retries", "1", "--retries", "1", "--js-runtimes", "deno:" + deno,
            "--extractor-args", "youtube:formats=incomplete", "--skip-download", "--ignore-no-formats-error", "--dump-single-json" })
            info.ArgumentList.Add(arg);
        if (flatPlaylist)
        {
            info.ArgumentList.Add("--flat-playlist");
            info.ArgumentList.Add("--playlist-end");
            info.ArgumentList.Add("15");
        }
        else info.ArgumentList.Add("--no-playlist");
        if (cookiePath != null)
        {
            info.ArgumentList.Add("--cookies");
            info.ArgumentList.Add(cookiePath);
        }
        info.ArgumentList.Add("--");
        info.ArgumentList.Add(url);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 yt-dlp。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(ct); }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
        }
        return ParseMetadataResult(process.ExitCode, await stdout, await stderr);
    }

    internal static Metadata ParseMetadataResult(int exitCode, string output, string diagnostic)
    {
        if (exitCode != 0 || string.IsNullOrWhiteSpace(output)) throw ExtractionError(diagnostic);
        return new Metadata(JsonDocument.Parse(output), diagnostic);
    }

    internal static async Task<YouTubeLiveSource> ResolveChannelAsync(string liveUrl, string? quality, string? titleFilter,
        Func<string, bool, CancellationToken, Task<Metadata>> read, CancellationToken ct, StreamListings listings, string cookieFingerprint)
    {
        var filter = titleFilter?.Trim();
        if (string.IsNullOrEmpty(filter))
        {
            // Leave time for the streams tab even when the /live redirect stalls.
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var direct = await read(liveUrl, false, quick.Token);
                var directStatus = Text(direct.RootElement, "live_status");
                if (directStatus == "is_live") return ChooseSource(direct.RootElement, quality, direct.Diagnostic);
                if (directStatus is not ("was_live" or "post_live" or "is_upcoming" or "not_live")
                    && AccessDiagnostic(direct.Diagnostic) is string denied) throw new InvalidOperationException(denied);
            }
            catch (InvalidOperationException ex) when (ex.Message is not (BotCheck or CookieInvalid or LoginRequired)) { }
            catch (JsonException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        string offline = string.IsNullOrEmpty(filter) ? ChannelOffline
            : "Not Live (未开播)：未找到匹配标题的 YouTube 直播。";
        var key = (Url: liveUrl[..^"/live".Length] + "/streams", Cookie: cookieFingerprint);
        ListedVideo[]? entries = null;
        try
        {
            entries = await listings.GetAsync(key, async listToken =>
            {
                using var list = await read(key.Url, true, listToken);
                return ReadListing(list);
            }, ct);
            string id = SelectLiveVideo(entries, filter, offline);
            using var video = await read(WatchUrl + id, false, ct);
            // The selected event may end or change title between reading the two documents.
            var status = Text(video.RootElement, "live_status");
            var title = Text(video.RootElement, "title");
            if (status == "is_live" && filter is { Length: > 0 } && title == null
                && AccessDiagnostic(video.Diagnostic) is string denied) throw new InvalidOperationException(denied);
            if (status is "was_live" or "post_live" or "not_live"
                || status == "is_live" && !MatchesTitle(title, filter))
            {
                listings.Invalidate(key, entries);
                throw new InvalidOperationException(offline);
            }
            return ChooseSource(video.RootElement, quality, video.Diagnostic);
        }
        catch (InvalidOperationException ex) when (ex.Message == Ended || ex.Message == ChannelOffline && offline != ChannelOffline)
        {
            if (ex.Message == Ended && entries != null) listings.Invalidate(key, entries);
            throw new InvalidOperationException(offline);
        }
    }

    internal sealed record ListedVideo(string Id, string? Title, string? Status);

    internal sealed class StreamListings(TimeProvider? timeProvider = null)
    {
        private sealed class Entry
        {
            internal readonly TaskCompletionSource<ListedVideo[]> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly CancellationTokenSource Cancellation = new(TimeSpan.FromSeconds(70));
            internal DateTimeOffset Expires = DateTimeOffset.MaxValue;
            internal int Waiters;
        }

        private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
        private readonly Dictionary<(string Url, string Cookie), Entry> _entries = [];

        internal async Task<ListedVideo[]> GetAsync((string Url, string Cookie) key,
            Func<CancellationToken, Task<ListedVideo[]>> read, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Entry entry;
            bool start;
            lock (_entries)
            {
                var now = _clock.GetUtcNow();
                foreach (var expired in _entries.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                    _entries.Remove(expired);
                start = !_entries.TryGetValue(key, out entry!);
                if (start) _entries[key] = entry = new();
                entry.Waiters++;
            }
            if (start) _ = PopulateAsync();
            try { return await entry.Result.Task.WaitAsync(ct); }
            finally
            {
                lock (_entries)
                {
                    if (--entry.Waiters == 0 && !entry.Result.Task.IsCompleted)
                    {
                        _entries.Remove(key);
                        entry.Cancellation.Cancel();
                    }
                }
            }

            async Task PopulateAsync()
            {
                try
                {
                    var videos = await read(entry.Cancellation.Token);
                    lock (_entries)
                    {
                        entry.Expires = _clock.GetUtcNow().AddSeconds(90);
                        entry.Result.TrySetResult(videos);
                    }
                }
                catch (Exception ex)
                {
                    lock (_entries)
                    {
                        if (_entries.GetValueOrDefault(key) == entry) _entries.Remove(key);
                        if (ex is OperationCanceledException) entry.Result.TrySetCanceled();
                        else entry.Result.TrySetException(ex);
                    }
                }
                finally { entry.Cancellation.Dispose(); }
            }
        }

        internal void Invalidate((string Url, string Cookie) key, ListedVideo[] videos)
        {
            lock (_entries)
            {
                if (_entries.TryGetValue(key, out var entry) && entry.Result.Task.IsCompletedSuccessfully
                    && ReferenceEquals(entry.Result.Task.Result, videos)) _entries.Remove(key);
            }
        }
    }

    private static ListedVideo[] ReadListing(Metadata list)
    {
        var root = list.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("entries", out var entries)
            || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(AccessDiagnostic(list.Diagnostic) ?? "YouTube 频道直播列表响应异常。");
        var videos = entries.EnumerateArray().Where(e => IsVideoId(Text(e, "id"))).Select(e =>
            new ListedVideo(Text(e, "id")!, Text(e, "title"), Text(e, "live_status"))).ToArray();
        if (videos.All(v => string.IsNullOrEmpty(v.Status)) && AccessDiagnostic(list.Diagnostic) is string denied)
            throw new InvalidOperationException(denied);
        return videos;
    }

    private static string SelectLiveVideo(ListedVideo[] entries, string? filter, string offline)
    {
        bool upcoming = false, unconfirmed = false;
        foreach (var entry in entries)
        {
            if (!MatchesTitle(entry.Title, filter)) continue;
            switch (entry.Status)
            {
                case "is_live": return entry.Id;
                case "is_upcoming": upcoming = true; break;
                case "not_live" or "was_live" or "post_live": break;
                default: unconfirmed = true; break;
            }
        }
        if (upcoming) throw new InvalidOperationException(Upcoming);
        if (unconfirmed) throw new InvalidOperationException("YouTube 暂时无法确认直播状态。");
        throw new InvalidOperationException(offline);
    }

    private static bool MatchesTitle(string? title, string? filter) => string.IsNullOrEmpty(filter)
        || title?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;

    private static string CreateCookieDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "lsg-yt-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).Create(security);
        }
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string Locate(string name, string variable)
    {
        string? configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathFullyQualified(configured) && File.Exists(configured)) return configured;
            throw new InvalidOperationException($"未找到配置的 {name} 可执行文件。");
        }
        string file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var bundled = Path.Combine(AppContext.BaseDirectory, file);
        return File.Exists(bundled) ? bundled : file;
    }

    internal static InvalidOperationException ExtractionError(string diagnostic)
    {
        if (diagnostic.Contains("live event will begin", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("premieres in ", StringComparison.OrdinalIgnoreCase))
            return new(Upcoming);
        if (diagnostic.Contains("live event has ended", StringComparison.OrdinalIgnoreCase))
            return new(Ended);
        if (diagnostic.Contains("does not have a streams tab", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("not currently live", StringComparison.OrdinalIgnoreCase))
            return new(ChannelOffline);
        return new(AccessDiagnostic(diagnostic) ?? "YouTube 暂时无法解析直播，请检查网络及 yt-dlp 版本。");
    }

    private const string CookieInvalid = "Cookie Invalid：YouTube 登录已失效，请更新 Cookie。";
    private const string LoginRequired = "YouTube 当前会话无法访问此视频，请检查登录状态和观看权限。";

    private static string? AccessDiagnostic(string diagnostic)
    {
        if (diagnostic.Contains("not a bot", StringComparison.OrdinalIgnoreCase)) return BotCheck;
        if (diagnostic.Contains("cookies are no longer valid", StringComparison.OrdinalIgnoreCase))
            return CookieInvalid;
        if (diagnostic.Contains("sign in", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("members-only", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("private video", StringComparison.OrdinalIgnoreCase))
            return LoginRequired;
        return null;
    }

    internal static YouTubeLiveSource ChooseSource(JsonElement root, string? quality, string diagnostic = "")
    {
        string? status = Text(root, "live_status");
        if (status == "is_upcoming") throw new InvalidOperationException(Upcoming);
        if (status is "was_live" or "post_live") throw new InvalidOperationException(Ended);
        if (status == "not_live") throw new InvalidOperationException("该 YouTube 地址是普通视频，请使用单场直播地址。");
        if (status != "is_live") throw new InvalidOperationException(AccessDiagnostic(diagnostic) ?? "YouTube 暂时无法确认直播状态。");
        if (!root.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array || formats.GetArrayLength() == 0)
            throw new InvalidOperationException(AccessDiagnostic(diagnostic) ?? "YouTube 直播未提供可用的播放格式。");
        var tracks = new List<(YouTubeTrack Track, bool AudioOnly, double Bitrate, double Language, string Timeline)>();
        foreach (var format in formats.EnumerateArray())
        {
            if (format.TryGetProperty("has_drm", out var drm) && drm.ValueKind == JsonValueKind.True) continue;
            string? location = Text(format, "url"), representation = null;
            string timeline = "";
            string? videoCodec = Text(format, "vcodec"), audioCodec = Text(format, "acodec");
            bool audioOnly = videoCodec == "none";
            switch (Text(format, "protocol"))
            {
                case "m3u8_native" or "m3u8":
                    break;
                case "https":
                    // These are numbered live fragments, not a continuous FFmpeg input.
                    // The audio and video sequence numbers refer to the same broadcast ID.
                    if ((audioOnly ? audioCodec is null or "none" : audioCodec != "none")
                        || !TryGetFragmentTimeline(location, audioOnly, out timeline)) continue;
                    break;
                case "http_dash_segments":
                    // FFmpeg's DASH demuxer exposes MPD Representation@id as stream metadata "id".
                    // yt-dlp may suffix a YouTube itag with "-dash" when HLS has the same itag.
                    var itag = Regex.Match(Text(format, "format_id") ?? "", @"\A(\d+)(?:-dash)?\z");
                    if (!itag.Success) continue;
                    representation = itag.Groups[1].Value;
                    location = Text(format, "manifest_url");
                    break;
                default:
                    continue;
            }
            if (!IsMediaUrl(location)) continue;
            if (!audioOnly && (string.IsNullOrEmpty(videoCodec) || Number(format, "height") <= 0)) continue;
            if (audioOnly && audioCodec == "none") continue;
            format.TryGetProperty("http_headers", out var headers);
            root.TryGetProperty("http_headers", out var defaults);
            var track = new YouTubeTrack(location!, Header(headers, defaults, "User-Agent"), Header(headers, defaults, "Referer"),
                audioOnly ? audioCodec ?? "unknown" : videoCodec!, (int)Number(format, "width"), (int)Number(format, "height"),
                Number(format, "fps"), audioCodec is null or "none" ? null : audioCodec, representation, timeline.Length > 0);
            tracks.Add((track, audioOnly, Number(format, "tbr"), Number(format, "language_preference"), timeline));
        }
        var audioByTimeline = tracks.Where(t => t.AudioOnly).OrderByDescending(t => t.Language)
            .ThenByDescending(t => t.Track.Codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) || t.Track.Codec == "aac")
            .ThenByDescending(t => t.Bitrate).GroupBy(t => t.Timeline)
            .ToDictionary(g => g.Key, g => g.First().Track, StringComparer.Ordinal);
        var videos = tracks.Where(t => !t.AudioOnly)
            .Select(t => (Video: t.Track, Audio: t.Track.AudioCodec == null ? audioByTimeline.GetValueOrDefault(t.Timeline) : null, t.Bitrate))
            .Where(t => t.Video.AudioCodec != null || t.Audio != null)
            .OrderByDescending(t => t.Video.Height).ThenByDescending(t => Math.Round(t.Video.Fps))
            .ThenBy(t => t.Video.LiveFragments)
            .ThenByDescending(t => t.Video.Codec.StartsWith("avc", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(t => t.Video.RepresentationId == null).ThenByDescending(t => t.Video.AudioCodec != null)
            .ThenByDescending(t => t.Bitrate).ToList();
        var cap = ParseQuality(quality);
        string? title = Text(root, "title");
        var qualities = videos.Select(v => QualityName(v.Video)).Distinct().ToArray();
        var resolved = DateTime.UtcNow;
        var broadcastId = Text(root, "id");
        var choices = videos.Select(v => new YouTubeLiveSource(v.Video, v.Audio, qualities, QualityName(v.Video), title)
            { ResolvedAtUtc = resolved, BroadcastId = broadcastId }).ToList();
        var selected = SelectAvailable(choices)
            ?? throw new InvalidOperationException(AccessDiagnostic(diagnostic) ?? "YouTube 当前没有可接入的带音轨直播格式。");
        var fallback = selected.Video.LiveFragments ? SelectAvailable(choices.Where(v => !v.Video.LiveFragments)) : null;
        // Keep lower rungs available when every input exceeded the user's FPS cap.
        double allowedFps = Math.Max(cap.Fps, Math.Round(selected.Video.Fps));
        var alternates = choices.Where(v => Math.Round(v.Video.Fps) <= allowedFps &&
                v.Video.Height <= selected.Video.Height && (v.Video.Height < selected.Video.Height ||
                Math.Round(v.Video.Fps) <= Math.Round(selected.Video.Fps)) && v.Video != selected.Video)
            .OrderByDescending(v => YouTubeFfmpeg.CanCopyVideo(v.Video.Codec))
            .ThenByDescending(v => v.Video.Height).ThenByDescending(v => Math.Round(v.Video.Fps))
            .ThenBy(v => v.Video.LiveFragments)
            .DistinctBy(v => (v.Quality, YouTubeFfmpeg.CanCopyVideo(v.Video.Codec))).ToArray();
        return selected with { Fallback = fallback, Alternates = alternates };

        YouTubeLiveSource? SelectAvailable(IEnumerable<YouTubeLiveSource> candidates)
        {
            // The input already ranks equal renditions by transport, codec and bitrate.
            var withinHeight = candidates.Where(v => v.Video.Height <= cap.Height);
            return withinHeight.FirstOrDefault(v => Math.Round(v.Video.Fps) <= cap.Fps)
                ?? withinHeight.OrderByDescending(v => v.Video.Height).ThenBy(v => v.Video.Fps).FirstOrDefault()
                ?? candidates.OrderBy(v => v.Video.Height).ThenBy(v => v.Video.Fps).FirstOrDefault();
        }
    }

    private static bool TryGetFragmentTimeline(string? url, bool audioOnly, out string timeline)
    {
        timeline = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || !uri.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath != "/videoplayback" || uri.Fragment.Length != 0) return false;
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (query["live"] != "1" || query["source"] != "yt_live_broadcast" || query["sq"] != null
            || string.IsNullOrEmpty(query["sig"] ?? query["signature"])
            || !int.TryParse(query["itag"], NumberStyles.None, CultureInfo.InvariantCulture, out int itag) || itag <= 0
            || query["mime"]?.StartsWith(audioOnly ? "audio/" : "video/", StringComparison.Ordinal) != true
            || query.GetValues("id") is not [string id] || string.IsNullOrWhiteSpace(id)) return false;
        timeline = id;
        return true;
    }

    private static (int Height, int Fps) ParseQuality(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality) || quality.Equals("auto", StringComparison.OrdinalIgnoreCase)
            || quality.Equals("OD", StringComparison.OrdinalIgnoreCase)) return (2160, 60);
        var match = Regex.Match(quality, @"\A([1-9]\d{1,3})p(\d{2,3})?\z", RegexOptions.IgnoreCase);
        if (!match.Success) throw new InvalidOperationException("YouTube 画质格式无效。");
        return (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 30);
    }

    private static string QualityName(YouTubeTrack track) => FormattableString.Invariant(
        $"{track.Height}p{(track.Fps > 30.5 ? Math.Round(track.Fps).ToString(CultureInfo.InvariantCulture) : "")}");

    private static bool IsMediaUrl(string? raw) => Uri.TryCreate(raw, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (uri.Host is "youtube.com" or "googlevideo.com" || uri.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase));

    private static string? Header(JsonElement format, JsonElement defaults, string key)
    {
        string? value = Text(format, key) ?? Text(defaults, key);
        return value != null && value.All(c => c is >= ' ' and <= '~') ? value : null;
    }

    private static string? Text(JsonElement json, string key) => json.ValueKind == JsonValueKind.Object
        && json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static double Number(JsonElement json, string key) => json.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number) ? number : 0;
}
