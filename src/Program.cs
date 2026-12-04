#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LiveStreamGateway;

// -------------------------------------------------------------
// Top-Level Application Setup
// -------------------------------------------------------------
#if WINDOWS_TRAY
using var windowsTray = WindowsTrayHost.Start($"http://127.0.0.1:{Globals.HTTP_PORT}/");
if (windowsTray is null) return;
try
{
bool interactiveConsole = false;
#else
bool interactiveConsole = !Console.IsInputRedirected && !Console.IsOutputRedirected;
#endif
try {
    Console.Title = "LiveStreamGateway - .NET 10";
    if (interactiveConsole) Console.CursorVisible = false;
    Console.OutputEncoding = Encoding.UTF8;
} catch { }

if (!await LoadConfigAsync())
{
    ShowError($"无法加载 {Globals.CONFIG_FILE_NAME}，请检查文件。");
    Environment.ExitCode = 1;
    return;
}

Globals.LocalIp = GetLocalIPAddress();

// Configure WebApplication
#if WINDOWS_TRAY
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
#else
var builder = WebApplication.CreateBuilder(args);
#endif

// 容器环境中保留应用生命周期和故障日志，但关闭逐请求 Information 噪声。
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

// Configure Kestrel to listen on the specified port
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(Globals.HTTP_PORT);
});

// Add Hosted Services for HealthCheck and UI Render
#if !WINDOWS_TRAY
builder.Services.AddHostedService<RenderService>();
#endif
builder.Services.AddHostedService<StreamManagerService>();
builder.Services.AddSingleton<AdminAuthService>();
builder.Services.AddSingleton<PlaybackTokenRateLimiter>();

var app = builder.Build();
var adminAuth = app.Services.GetRequiredService<AdminAuthService>();
var playbackTokenRateLimiter = app.Services.GetRequiredService<PlaybackTokenRateLimiter>();

// 密码、会话和令牌变更串行执行；等待后再经过下方鉴权，避免旧会话复活旧密码派生密钥。
using var adminAuthMutationGate = new AdminAuthMutationGate();
app.Use((HttpContext context, RequestDelegate next) => adminAuthMutationGate.InvokeAsync(context, next));

// 管理 API 安全边界：播放链路及健康检查保持公开，其余 /api/* 必须持有登录会话。
// SameSite=Strict 会话 Cookie 配合自定义请求头，阻断常见 CSRF 表单请求。
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (context.Request.Path.StartsWithSegments("/api"))
            context.Response.Headers["Cache-Control"] = "no-store";
        return Task.CompletedTask;
    });

    string path = context.Request.Path.Value ?? "";
    bool publicApi = path.Equals("/api/health", StringComparison.OrdinalIgnoreCase) ||
                     path.Equals("/api/ready", StringComparison.OrdinalIgnoreCase) ||
                     path.Equals("/api/auth/session", StringComparison.OrdinalIgnoreCase) ||
                     path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase) ||
                     path.Equals("/api/auth/setup", StringComparison.OrdinalIgnoreCase);

    if (context.Request.Path.StartsWithSegments("/api") && !publicApi)
    {
        if (!adminAuth.IsAuthenticated(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers["WWW-Authenticate"] = "LSG-Session realm=\"LiveStreamGateway\"";
            await context.Response.WriteAsJsonAsync(new { error = "管理会话无效或已过期，请重新登录" });
            return;
        }

        bool unsafeMethod = !HttpMethods.IsGet(context.Request.Method) &&
                            !HttpMethods.IsHead(context.Request.Method) &&
                            !HttpMethods.IsOptions(context.Request.Method);
        if (unsafeMethod && context.Request.Headers["X-LSG-Request"] != "1")
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "缺少管理请求校验头" });
            return;
        }
    }

    await next();
});

ManagementStaticFiles.Configure(app);

// 图标无需管理会话；Windows、Linux 及单文件发布均从同一内嵌资源读取。
app.MapGet("/favicon.ico", () => Results.Bytes(AppIconAssets.Favicon, "image/x-icon"));
app.MapGet("/app-icon.png", () => Results.Bytes(AppIconAssets.LogoPng, "image/png"));

// Ensure HLS directory exists for static files provider
if (!Directory.Exists(Globals.HLS_FULL_PATH))
{
    Directory.CreateDirectory(Globals.HLS_FULL_PATH);
}

// HLS 文件不通过通用静态目录暴露，避免绕过独立播放令牌；仅由下方受保护端点读取。

// -------------------------------------------------------------
// Management Authentication APIs
// -------------------------------------------------------------

app.MapGet("/api/auth/session", (HttpContext context) =>
{
    bool authenticated = adminAuth.IsAuthenticated(context.Request);
    bool setupRequired = !adminAuth.IsPasswordConfigured;
    return Results.Json(new
    {
        authenticated,
        setupRequired,
        sessionLifetimeSeconds = (int)AdminAuthService.SessionLifetime.TotalSeconds,
        secureTransport = context.Request.IsHttps
    });
});

app.MapPost("/api/auth/login", (AuthLoginRequest request, HttpContext context) =>
{
    if (!adminAuth.IsPasswordConfigured)
        return Results.Json(new { error = "管理员密码尚未初始化" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    if (request.Password.Length > 256)
        return Results.BadRequest(new { error = "密码格式无效" });

    string clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    bool valid = adminAuth.TryValidateCredentials(request.Password, clientKey, out bool rateLimited, out TimeSpan retryAfter);
    if (!valid)
    {
        if (rateLimited)
        {
            int seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            context.Response.Headers["Retry-After"] = seconds.ToString();
            Console.WriteLine($"[Security] 管理端登录触发限速，来源={clientKey}，等待={seconds}s");
            return Results.Json(new { error = "登录尝试过于频繁，请稍后再试", retryAfterSeconds = seconds }, statusCode: StatusCodes.Status429TooManyRequests);
        }

        return Results.Json(new { error = "密码错误" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    string token = adminAuth.CreateSession(request.Password);
    AdminAuthService.AppendSessionCookie(context.Response, token, context.Request.IsHttps);
    return Results.Ok(new { success = true, expiresInSeconds = (int)AdminAuthService.SessionLifetime.TotalSeconds });
});

app.MapPost("/api/auth/logout", (HttpContext context) =>
{
    adminAuth.RevokeSession(context.Request);
    AdminAuthService.DeleteSessionCookie(context.Response, context.Request.IsHttps);
    return Results.Ok(new { success = true });
});

// 首次安装引导：尚未配置密码时可直接由 Web 面板创建；专用请求头用于阻止普通跨站表单误触发。
app.MapPost("/api/auth/setup", async (HttpContext context) =>
{
    if (adminAuth.IsPasswordConfigured)
        return Results.Conflict(new { error = "管理员密码已经初始化" });
    if (context.Request.Headers["X-LSG-Request"] != "1")
        return Results.BadRequest(new { error = "缺少首次设置请求校验头" });

    if (context.Request.ContentLength is > 2048)
        return Results.BadRequest(new { error = "密码请求体过大" });

    var setupRequest = new AuthSetupRequest();
    if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
    {
        try
        {
            setupRequest = await context.Request.ReadFromJsonAsync<AuthSetupRequest>() ?? new AuthSetupRequest();
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "首次设置请求格式无效" });
        }
        catch (BadHttpRequestException)
        {
            return Results.BadRequest(new { error = "首次设置请求格式无效" });
        }
    }
    else
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
        setupRequest.Password = (await reader.ReadToEndAsync()).TrimEnd('\r', '\n');
    }

    string password = setupRequest.Password;
    string? passwordError = AdminAuthService.ValidateNewPassword(password);
    if (passwordError != null)
        return Results.BadRequest(new { error = passwordError });

    PlaybackTokenCredentials playbackCredentials = PlaybackTokenProtector.Create(password);
    lock (Globals.ConfigLock)
    {
        if (!string.IsNullOrWhiteSpace(Globals.Config.AdminPasswordHash))
            return Results.Conflict(new { error = "管理员密码已经初始化" });
        Globals.Config.AdminPasswordHash = AdminAuthService.HashPassword(password);
        Globals.Config.PlaybackTokenHash = playbackCredentials.Hash;
        Globals.Config.PlaybackTokenEncrypted = playbackCredentials.Encrypted;
    }

    if (!await SaveConfigAsync())
    {
        lock (Globals.ConfigLock)
        {
            Globals.Config.AdminPasswordHash = "";
            Globals.Config.PlaybackTokenHash = "";
            Globals.Config.PlaybackTokenEncrypted = "";
        }
        return Results.Json(new { error = "密码配置写入失败" }, statusCode: StatusCodes.Status500InternalServerError);
    }

    adminAuth.InvalidateAllSessions();
    string token = adminAuth.CreateSession(password);
    AdminAuthService.AppendSessionCookie(context.Response, token, context.Request.IsHttps);
    Console.WriteLine("[Security] 管理员密码与独立播放令牌已通过首次设置引导创建");
    bool playbackTokenAuthEnabled;
    lock (Globals.ConfigLock)
        playbackTokenAuthEnabled = Globals.Config.PlaybackTokenAuthEnabled;
    return Results.Ok(new
    {
        success = true,
        playbackToken = playbackCredentials.Token,
        m3uPath = playbackTokenAuthEnabled
            ? $"/p/{playbackCredentials.Token}.m3u"
            : "/jellyfin.m3u"
    });
});

app.MapPost("/api/auth/change-password", async (AuthPasswordChangeRequest request, HttpContext context) =>
{
    string? passwordError = AdminAuthService.ValidateNewPassword(request.NewPassword);
    if (passwordError != null)
        return Results.BadRequest(new { error = passwordError });
    if (request.NewPassword == request.CurrentPassword)
        return Results.BadRequest(new { error = "新密码不能与当前密码相同" });

    string clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    bool valid = adminAuth.TryValidateCredentials(request.CurrentPassword, clientKey, out bool rateLimited, out TimeSpan retryAfter);
    if (!valid)
    {
        if (rateLimited)
        {
            int seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            context.Response.Headers["Retry-After"] = seconds.ToString();
            return Results.Json(new { error = "验证尝试过于频繁，请稍后再试", retryAfterSeconds = seconds }, statusCode: StatusCodes.Status429TooManyRequests);
        }
        return Results.Json(new { error = "当前密码错误" }, statusCode: StatusCodes.Status403Forbidden);
    }

    string oldHash;
    string oldPlaybackHash;
    string oldPlaybackEncrypted;
    lock (Globals.ConfigLock)
    {
        oldHash = Globals.Config.AdminPasswordHash;
        oldPlaybackHash = Globals.Config.PlaybackTokenHash;
        oldPlaybackEncrypted = Globals.Config.PlaybackTokenEncrypted;
    }

    string playbackToken;
    if (string.IsNullOrWhiteSpace(oldPlaybackHash) && string.IsNullOrWhiteSpace(oldPlaybackEncrypted))
    {
        playbackToken = PlaybackTokenProtector.Create(request.CurrentPassword).Token;
    }
    else if (!PlaybackTokenProtector.TryUnprotect(oldPlaybackEncrypted, request.CurrentPassword, out playbackToken) ||
             !PlaybackTokenProtector.ValidateToken(playbackToken, oldPlaybackHash))
    {
        return Results.Json(new { error = "无法解密现有播放令牌，密码未更改；请先修复配置或轮换播放令牌" }, statusCode: StatusCodes.Status500InternalServerError);
    }

    string newPlaybackHash = PlaybackTokenProtector.HashToken(playbackToken);
    string newPlaybackEncrypted = PlaybackTokenProtector.Protect(playbackToken, request.NewPassword);
    lock (Globals.ConfigLock)
    {
        Globals.Config.AdminPasswordHash = AdminAuthService.HashPassword(request.NewPassword);
        Globals.Config.PlaybackTokenHash = newPlaybackHash;
        Globals.Config.PlaybackTokenEncrypted = newPlaybackEncrypted;
    }

    if (!await SaveConfigAsync())
    {
        lock (Globals.ConfigLock)
        {
            Globals.Config.AdminPasswordHash = oldHash;
            Globals.Config.PlaybackTokenHash = oldPlaybackHash;
            Globals.Config.PlaybackTokenEncrypted = oldPlaybackEncrypted;
        }
        return Results.Json(new { error = "新密码写入失败" }, statusCode: StatusCodes.Status500InternalServerError);
    }

    adminAuth.InvalidateAllSessions();
    string token = adminAuth.CreateSession(request.NewPassword);
    AdminAuthService.AppendSessionCookie(context.Response, token, context.Request.IsHttps);
    Console.WriteLine("[Security] 管理员密码已修改，旧会话已全部失效");
    return Results.Ok(new { success = true });
});

app.MapPost("/api/playback-token/rotate", async (HttpContext context) =>
{
    if (!adminAuth.TryGetPlaybackTokenProtection(context.Request, out var sessionProtection))
        return Results.Json(new { error = "管理会话无法恢复令牌密钥，请重新登录" }, statusCode: StatusCodes.Status401Unauthorized);
    using var protection = sessionProtection!;

    string oldHash;
    string oldEncrypted;
    lock (Globals.ConfigLock)
    {
        oldHash = Globals.Config.PlaybackTokenHash;
        oldEncrypted = Globals.Config.PlaybackTokenEncrypted;
    }

    PlaybackTokenCredentials credentials;
    do
    {
        credentials = PlaybackTokenProtector.Create(protection);
    }
    while (!string.IsNullOrWhiteSpace(oldHash) && PlaybackTokenProtector.ValidateToken(credentials.Token, oldHash));

    lock (Globals.ConfigLock)
    {
        Globals.Config.PlaybackTokenHash = credentials.Hash;
        Globals.Config.PlaybackTokenEncrypted = credentials.Encrypted;
    }

    if (!await SaveConfigAsync())
    {
        lock (Globals.ConfigLock)
        {
            Globals.Config.PlaybackTokenHash = oldHash;
            Globals.Config.PlaybackTokenEncrypted = oldEncrypted;
        }
        return Results.Json(new { error = "播放令牌写入失败，旧令牌仍然有效" }, statusCode: StatusCodes.Status500InternalServerError);
    }

    playbackTokenRateLimiter.ResetAll();
    adminAuth.InvalidateAllSessions();
    string sessionToken = adminAuth.CreateSession(protection, credentials.Token);
    AdminAuthService.AppendSessionCookie(context.Response, sessionToken, context.Request.IsHttps);
    bool playbackTokenAuthEnabled;
    lock (Globals.ConfigLock)
        playbackTokenAuthEnabled = Globals.Config.PlaybackTokenAuthEnabled;
    string m3uUrl = playbackTokenAuthEnabled
        ? $"{ResolveEffectiveBaseUrl(context.Request)}/p/{credentials.Token}.m3u"
        : $"{ResolveEffectiveBaseUrl(context.Request)}/jellyfin.m3u";
    Console.WriteLine(playbackTokenAuthEnabled
        ? "[Security] 独立播放令牌已轮换，旧 M3U/HLS 地址立即失效"
        : "[Security] 独立播放令牌已轮换，当前无令牌播放地址保持不变");
    return Results.Ok(new { success = true, playbackToken = credentials.Token, m3uUrl });
});

app.MapPost("/api/playback-token/auth", async (PlaybackTokenAuthRequest request) =>
{
    bool oldValue;
    lock (Globals.ConfigLock)
    {
        if (request.Enabled && string.IsNullOrWhiteSpace(Globals.Config.PlaybackTokenHash))
            return Results.Conflict(new { error = "尚未生成播放令牌，请先轮换生成 6 位数字令牌" });

        oldValue = Globals.Config.PlaybackTokenAuthEnabled;
        Globals.Config.PlaybackTokenAuthEnabled = request.Enabled;
    }

    if (!await SaveConfigAsync())
    {
        lock (Globals.ConfigLock)
            Globals.Config.PlaybackTokenAuthEnabled = oldValue;
        return Results.Json(new { error = "播放令牌鉴权设置写入失败" }, statusCode: StatusCodes.Status500InternalServerError);
    }

    playbackTokenRateLimiter.ResetAll();
    Console.WriteLine($"[Security] 播放令牌鉴权已{(request.Enabled ? "启用" : "关闭")}");
    return Results.Ok(new { success = true, enabled = request.Enabled });
});

// -------------------------------------------------------------
// RESTful Management APIs
// -------------------------------------------------------------

// 0. 自动获取直播间主播名称与推荐 ID (自动探测平台与清理 URL)
static async Task<IResult> ProbeYouTubeAsync(string? url, string? titleFilter, CancellationToken ct)
{
    if (!YouTubeExtractor.TryNormalizeUrl(url, out var cleanUrl, out var roomId, out var isChannel))
        return Results.BadRequest(new { error = "请输入有效的 YouTube 单场直播或频道链接" });
    titleFilter = isChannel ? titleFilter?.Trim() : null;
    string suggestedId = YouTubeExtractor.SuggestedChannelId(cleanUrl, roomId, isChannel, titleFilter);
    string? cookie;
    lock (Globals.ConfigLock) Globals.Config.CookieProfiles.TryGetValue("youtube", out cookie);
    try
    {
        var source = await YouTubeExtractor.ResolveAsync(cleanUrl, "auto", cookie, ct, titleFilter);
        return Results.Ok(new { success = true, platform = "youtube", cleanUrl, roomId,
            name = string.IsNullOrWhiteSpace(source.Title) ? roomId : source.Title,
            suggestedId, title = source.Title, qualities = source.AvailableQualities });
    }
    catch (InvalidOperationException ex)
    {
        string name = isChannel ? $"{roomId} {titleFilter}".TrimEnd() : suggestedId;
        return Results.Ok(new { success = false, platform = "youtube", cleanUrl, roomId,
            name, suggestedId, qualities = Array.Empty<string>(), message = ex.Message });
    }
}

app.MapGet("/api/probe", ProbeYouTubeAsync);
app.MapGet("/api/channels/fetch-info", async (string? url, string? platform, string? titleFilter, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(url))
        return Results.BadRequest(new { error = "请输入直播间链接或房间号" });

    string input = url.Trim();
    string detectedPlatform = (platform ?? "").ToLower();
    string cleanUrl = input;
    string roomId = "";

    if (detectedPlatform == "youtube" || IsYouTubeAddress(input))
        return await ProbeYouTubeAsync(input, titleFilter, ct);

    // 1. 智能探测平台 & 清理 URL 冗余跟踪参数
    if (input.Contains("bilibili.com") || input.Contains("b23.tv"))
    {
        detectedPlatform = "bilibili";
        var m = System.Text.RegularExpressions.Regex.Match(input, @"(?:live\.bilibili\.com/|b23\.tv/)(\d+)");
        if (m.Success)
        {
            roomId = m.Groups[1].Value;
            cleanUrl = $"https://live.bilibili.com/{roomId}";
        }
        else
        {
            roomId = input.Split('?')[0].TrimEnd('/').Split('/').Last();
            cleanUrl = $"https://live.bilibili.com/{roomId}";
        }
    }
    else if (input.Contains("huya.com"))
    {
        detectedPlatform = "huya";
        var m = System.Text.RegularExpressions.Regex.Match(input, @"huya\.com/([a-zA-Z0-9_-]+)");
        if (m.Success)
        {
            roomId = m.Groups[1].Value;
            cleanUrl = $"https://www.huya.com/{roomId}";
        }
        else
        {
            roomId = input.Split('?')[0].TrimEnd('/').Split('/').Last();
            cleanUrl = $"https://www.huya.com/{roomId}";
        }
    }
    else if (input.Contains("douyu.com"))
    {
        detectedPlatform = "douyu";
        var mRid = System.Text.RegularExpressions.Regex.Match(input, @"rid=(\d+)");
        var mNum = System.Text.RegularExpressions.Regex.Match(input, @"douyu\.com/(\d+)");
        if (mRid.Success) roomId = mRid.Groups[1].Value;
        else if (mNum.Success) roomId = mNum.Groups[1].Value;
        else
        {
            roomId = input.Split('?')[0].TrimEnd('/').Split('/').Last();
        }
        cleanUrl = $"https://www.douyu.com/{roomId}";
    }
    else
    {
        // 纯数字或房间号输入
        if (string.IsNullOrEmpty(detectedPlatform))
        {
            detectedPlatform = "huya";
        }
        roomId = input.Split('?')[0].TrimEnd('/').Split('/').Last();
        if (detectedPlatform == "huya") cleanUrl = $"https://www.huya.com/{roomId}";
        else if (detectedPlatform == "douyu") cleanUrl = $"https://www.douyu.com/{roomId}";
        else if (detectedPlatform == "bilibili") cleanUrl = $"https://live.bilibili.com/{roomId}";
    }

    try
    {
        string? name = null;
        string? suggestedId = null;
        string? title = null;

        if (detectedPlatform == "huya")
        {
            suggestedId = $"huya_{roomId.ToLower()}";

            string pageUrl = cleanUrl.StartsWith("http") ? cleanUrl : $"https://www.huya.com/{roomId}";
            using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            
            using var resp = await Globals.HttpClient.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                string html = await resp.Content.ReadAsStringAsync();
                var hostMatch = System.Text.RegularExpressions.Regex.Match(html, @"host-name"" title=""([^""]+)""");
                var titleMatch = System.Text.RegularExpressions.Regex.Match(html, @"host-title"" title=""([^""]+)""");
                
                string hostName = hostMatch.Success ? hostMatch.Groups[1].Value.Trim() : "";
                title = titleMatch.Success ? titleMatch.Groups[1].Value.Trim() : "";
                
                if (!string.IsNullOrEmpty(hostName))
                {
                    name = $"虎牙-{hostName}";
                }
                else
                {
                    name = $"虎牙-{roomId}";
                }
            }
        }
        else if (detectedPlatform == "douyu")
        {
            suggestedId = $"douyu_{roomId}";
            string canonicalRoomId = await DouyuRoomResolver.ResolveCanonicalRoomIdAsync(Globals.HttpClient, cleanUrl);
            string apiUrl = $"https://open.douyucdn.cn/api/RoomApi/room/{canonicalRoomId}";
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            
            using var resp = await Globals.HttpClient.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var jsonStr = await resp.Content.ReadAsStringAsync();
                var json = System.Text.Json.Nodes.JsonNode.Parse(jsonStr);
                string owner = json?["data"]?["owner_name"]?.GetValue<string>() ?? "";
                title = json?["data"]?["room_name"]?.GetValue<string>() ?? "";
                
                name = !string.IsNullOrEmpty(owner) ? $"斗鱼-{owner}" : $"斗鱼-{roomId}";
            }
        }
        else if (detectedPlatform == "bilibili")
        {
            suggestedId = $"bilibili_{roomId}";

            string userApi = $"https://api.live.bilibili.com/live_user/v1/UserInfo/get_anchor_in_room?roomid={roomId}";
            string roomApi = $"https://api.live.bilibili.com/room/v1/Room/get_info?room_id={roomId}";
            
            using var uReq = new HttpRequestMessage(HttpMethod.Get, userApi);
            uReq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            using var uResp = await Globals.HttpClient.SendAsync(uReq);

            string anchorName = "";
            if (uResp.IsSuccessStatusCode)
            {
                var uJson = System.Text.Json.Nodes.JsonNode.Parse(await uResp.Content.ReadAsStringAsync());
                anchorName = uJson?["data"]?["info"]?["uname"]?.GetValue<string>() ?? "";
            }

            using var rReq = new HttpRequestMessage(HttpMethod.Get, roomApi);
            rReq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            using var rResp = await Globals.HttpClient.SendAsync(rReq);
            if (rResp.IsSuccessStatusCode)
            {
                var rJson = System.Text.Json.Nodes.JsonNode.Parse(await rResp.Content.ReadAsStringAsync());
                title = rJson?["data"]?["title"]?.GetValue<string>() ?? "";
            }

            name = !string.IsNullOrEmpty(anchorName) ? $"B站-{anchorName}" : $"B站-{roomId}";
        }

        if (string.IsNullOrEmpty(name))
        {
            name = $"{detectedPlatform}_{roomId}";
        }

        return Results.Json(new
        {
            success = true,
            platform = detectedPlatform,
            cleanUrl,
            roomId,
            name,
            suggestedId,
            title
        });
    }
    catch (Exception ex)
    {
        return Results.Ok(new { 
            success = false, 
            platform = detectedPlatform,
            cleanUrl,
            name = $"{detectedPlatform}_{roomId}",
            suggestedId = $"{detectedPlatform}_{roomId}",
            message = $"自动获取失败: {ex.Message}" 
        });
    }
});

// 1. 获取全局系统状态与频道状态大盘
app.MapGet("/api/status", (HttpRequest request) =>
{
    var uptime = DateTime.UtcNow - Globals.StartTimeUtc;
    var channelStatusList = new List<object>();
    bool playbackTokenAvailable = adminAuth.TryGetPlaybackToken(request, out string playbackToken);
    bool playbackTokenAuthEnabled;
    bool playbackTokenConfigured;
    lock (Globals.ConfigLock)
    {
        playbackTokenAuthEnabled = Globals.Config.PlaybackTokenAuthEnabled;
        playbackTokenConfigured = !string.IsNullOrWhiteSpace(Globals.Config.PlaybackTokenHash);
    }
    bool playbackAccessAvailable = !playbackTokenAuthEnabled || playbackTokenAvailable;
    string playbackPrefix = playbackTokenAuthEnabled && playbackTokenAvailable
        ? $"/p/{Uri.EscapeDataString(playbackToken)}"
        : "";
    string playbackM3uPath = playbackTokenAuthEnabled && playbackTokenAvailable
        ? $"{playbackPrefix}.m3u"
        : "/jellyfin.m3u";

    string effectiveBaseUrl = ResolveEffectiveBaseUrl(request);
    string displayHost = "";
    string clientHost = "";
    try
    {
        var uri = new Uri(effectiveBaseUrl);
        displayHost = uri.Authority;
        clientHost = uri.Host;
    }
    catch
    {
        displayHost = request.Host.HasValue ? request.Host.Value : $"{Globals.LocalIp}:{Globals.HTTP_PORT}";
        clientHost = request.Host.Host;
    }

    lock (Globals.StatusLock)
    {
        foreach (var channel in Globals.Config.Channels)
        {
            var status = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == channel.Id);
            string m3u8Path = Path.Combine(Globals.HLS_FULL_PATH, channel.Id, "stream.m3u8");
            bool isStreaming = channel.Enable &&
                status?.State == ChannelState.Streaming &&
                IsFreshNonEmptyFile(m3u8Path, TimeSpan.FromSeconds(Globals.HLS_MANIFEST_FRESH_SECONDS));

            string platformKey = (channel.Platform ?? "").ToLower();
            Globals.PlatformCookieStatuses.TryGetValue(platformKey, out var cookieStatus);
            var performance = Globals.StreamManager?.GetYouTubePerformance(channel.Id);

            channelStatusList.Add(new
            {
                id = channel.Id,
                name = channel.Name,
                platform = channel.Platform,
                url = channel.Url,
                titleFilter = channel.TitleFilter,
                quality = string.IsNullOrEmpty(channel.Quality) ? "OD" : channel.Quality,
                actualQuality = isStreaming && platformKey == "youtube"
                    ? Globals.StreamManager?.GetYouTubeOutputQuality(channel.Id) : null,
                performanceFallback = performance?.Active ?? false,
                performanceFallbackReason = performance?.Reason,
                autoSleep = channel.AutoSleep,
                autoSleepEnabled = StreamManagerService.IsAutoSleepChannel(channel),
                cookieProfileKey = channel.CookieProfileKey ?? "",
                enable = channel.Enable,
                statusMessage = status?.Message ?? "未知",
                color = status?.Color.ToString() ?? "Gray",
                retryCount = status?.RetryCount ?? 0,
                channelState = status?.State.ToString() ?? "Idle",
                isLive = isStreaming,
                isCookieConfigured = cookieStatus?.Configured ?? (!string.IsNullOrWhiteSpace(channel.Cookies)),
                isCookieChecked = cookieStatus != null,
                isCookieValid = cookieStatus?.IsValid ?? false,
                isCookieNetworkError = cookieStatus?.IsNetworkError ?? false,
                cookieUsername = cookieStatus?.Username ?? "",
                cookieStatusMessage = cookieStatus?.Message ?? "",
                hlsUrl = playbackAccessAvailable ? $"{playbackPrefix}/live/{channel.Id}/stream.m3u8" : (string?)null,
                fullHlsUrl = playbackAccessAvailable ? $"{effectiveBaseUrl}{playbackPrefix}/live/{channel.Id}/stream.m3u8" : (string?)null
            });
        }
    }

    int activeCount = channelStatusList.Count(c => (bool)((dynamic)c).isLive);

    return Results.Json(new
    {
        version = Globals.APP_VERSION,
        serverStatus = "运行中",
        localIp = clientHost,
        httpPort = request.Host.Port ?? Globals.HTTP_PORT,
        displayHost = displayHost,
        customHost = Globals.Config.CustomHost ?? "",
        m3uUrl = playbackAccessAvailable ? $"{effectiveBaseUrl}{playbackM3uPath}" : (string?)null,
        playbackTokenAuthEnabled,
        playbackTokenConfigured,
        playbackTokenAvailable,
        uptimeSeconds = (int)uptime.TotalSeconds,
        uptimeText = $"{(int)uptime.TotalHours}小时 {uptime.Minutes}分 {uptime.Seconds}秒",
        activeStreams = activeCount,
        totalChannels = Globals.Config.Channels.Count,
        channels = channelStatusList,
        cookieStatuses = Globals.PlatformCookieStatuses
    });
});

// 2. 获取配置（绝不回传管理员哈希、Cookie 原文或频道运行时 Cookie 副本）
app.MapGet("/api/config", () =>
{
    lock (Globals.ConfigLock)
    {
        var safeChannels = Globals.Config.Channels.Select(channel => new
        {
            id = channel.Id,
            name = channel.Name,
            platform = channel.Platform,
            url = channel.Url,
            titleFilter = channel.TitleFilter,
            quality = channel.Quality,
            autoSleep = channel.AutoSleep,
            cookieProfileKey = channel.CookieProfileKey ?? "",
            enable = channel.Enable
        }).ToArray();
        var cookieConfigured = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["huya"] = Globals.Config.CookieProfiles.TryGetValue("huya", out string? huya) && !string.IsNullOrWhiteSpace(huya),
            ["douyu"] = Globals.Config.CookieProfiles.TryGetValue("douyu", out string? douyu) && !string.IsNullOrWhiteSpace(douyu),
            ["bilibili"] = Globals.Config.CookieProfiles.TryGetValue("bilibili", out string? bilibili) && !string.IsNullOrWhiteSpace(bilibili),
            ["youtube"] = Globals.Config.CookieProfiles.TryGetValue("youtube", out string? youtube) && !string.IsNullOrWhiteSpace(youtube)
        };

        return Results.Json(new
        {
            customHost = Globals.Config.CustomHost ?? "",
            playbackTokenAuthEnabled = Globals.Config.PlaybackTokenAuthEnabled,
            channels = safeChannels,
            cookieConfigured,
            cookieStatuses = Globals.PlatformCookieStatuses
        });
    }
});

// 3. 添加或更新频道
app.MapPost("/api/channels", async (ChannelConfig newChannel, bool? createOnly) =>
{
    if (string.IsNullOrWhiteSpace(newChannel.Url))
        return Results.BadRequest(new { error = "直播间链接不能为空" });

    string url = newChannel.Url.Trim();
    string platform = (newChannel.Platform ?? "").ToLower();

    // 自动判定平台
    if (string.IsNullOrEmpty(platform) || platform == "auto")
    {
        if (IsYouTubeAddress(url)) platform = "youtube";
        else if (url.Contains("bilibili.com") || url.Contains("b23.tv")) platform = "bilibili";
        else if (url.Contains("huya.com")) platform = "huya";
        else if (url.Contains("douyu.com")) platform = "douyu";
        else platform = "huya";
    }

    // 自动清洗 URL 冗余参数
    if (platform == "youtube")
    {
        if (!YouTubeExtractor.TryNormalizeUrl(url, out var cleanUrl, out var sourceId, out var isChannel))
            return Results.BadRequest(new { error = "请输入有效的 YouTube 单场直播或频道链接" });
        newChannel.Url = cleanUrl;
        if (!isChannel) newChannel.TitleFilter = null;
        if (string.IsNullOrWhiteSpace(newChannel.Id))
            newChannel.Id = YouTubeExtractor.SuggestedChannelId(cleanUrl, sourceId, isChannel, newChannel.TitleFilter);
        if (string.IsNullOrWhiteSpace(newChannel.Quality) || newChannel.Quality == "OD") newChannel.Quality = "auto";
        if (newChannel.Quality != "auto" && !Regex.IsMatch(newChannel.Quality, @"^[1-9]\d{1,3}p(?:[1-9]\d{0,2})?$"))
            return Results.BadRequest(new { error = "YouTube 画质格式应为 auto、1080p60 或 480p 等" });
    }
    else if (platform == "bilibili")
    {
        var m = System.Text.RegularExpressions.Regex.Match(url, @"(?:live\.bilibili\.com/|b23\.tv/)(\d+)");
        if (m.Success) newChannel.Url = $"https://live.bilibili.com/{m.Groups[1].Value}";
        else newChannel.Url = url.Split('?')[0];
    }
    else if (platform == "huya")
    {
        var m = System.Text.RegularExpressions.Regex.Match(url, @"huya\.com/([a-zA-Z0-9_-]+)");
        if (m.Success) newChannel.Url = $"https://www.huya.com/{m.Groups[1].Value}";
        else newChannel.Url = url.Split('?')[0];
    }
    else if (platform == "douyu")
    {
        var mRid = System.Text.RegularExpressions.Regex.Match(url, @"rid=(\d+)");
        var mNum = System.Text.RegularExpressions.Regex.Match(url, @"douyu\.com/(\d+)");
        if (mRid.Success) newChannel.Url = $"https://www.douyu.com/{mRid.Groups[1].Value}";
        else if (mNum.Success) newChannel.Url = $"https://www.douyu.com/{mNum.Groups[1].Value}";
        else newChannel.Url = url.Split('?')[0];
    }

    newChannel.Platform = platform;
    if (platform != "youtube") newChannel.TitleFilter = null;
    newChannel.CookieProfileKey = platform; // 固化绑定平台 Cookie

    if (string.IsNullOrWhiteSpace(newChannel.Name))
    {
        newChannel.Name = $"{platform}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    }

    if (string.IsNullOrWhiteSpace(newChannel.Id))
    {
        newChannel.Id = $"{platform}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    }
    else
    {
        newChannel.Id = newChannel.Id.Trim().Replace(" ", "_");
    }

    bool sourceChanged = false;
    lock (Globals.ConfigLock)
    {
        var existing = Globals.Config.Channels.FirstOrDefault(c => c.Id == newChannel.Id);
        if (platform == "youtube" && existing != null && createOnly == true)
            return Results.Conflict(new { error = "频道 ID 已存在，请更换 ID 或编辑原频道" });
        if (platform == "youtube" && existing == null &&
            !Regex.IsMatch(newChannel.Id, @"\A[\p{L}\p{N}_-][\p{L}\p{M}\p{N}._-]*\z"))
            return Results.BadRequest(new { error = "YouTube 频道 ID 只能包含字母、数字、点、下划线或短横线，不能以点开头" });
        if (existing != null)
        {
            sourceChanged = (platform == "youtube" || existing.Platform == "youtube") &&
                (existing.Platform != platform || existing.Quality != newChannel.Quality || existing.Url != newChannel.Url ||
                 !string.Equals(existing.TitleFilter, newChannel.TitleFilter, StringComparison.OrdinalIgnoreCase));
            existing.Name = newChannel.Name;
            existing.Platform = newChannel.Platform;
            existing.Url = newChannel.Url;
            existing.Quality = string.IsNullOrWhiteSpace(newChannel.Quality) ? "OD" : newChannel.Quality;
            existing.TitleFilter = newChannel.TitleFilter;
            existing.CookieProfileKey = platform;
            existing.Enable = newChannel.Enable;
            existing.AutoSleep = newChannel.AutoSleep;
        }
        else
        {
            newChannel.Quality = string.IsNullOrWhiteSpace(newChannel.Quality) ? "OD" : newChannel.Quality;
            newChannel.CookieProfileKey = platform;
            Globals.Config.Channels.Add(newChannel);
        }

        RefreshChannelCookies();
    }

    await SaveConfigAsync();
    if ((sourceChanged || platform == "youtube") && Globals.StreamManager is { } manager)
        await manager.ApplyEditedSourceAsync(newChannel.Id, reopen: sourceChanged);
    Globals.StreamManager?.NotifyConfigChanged();

    return Results.Ok(new { success = true, channel = newChannel });
});

// 4. 持久化频道卡片顺序（仅调整列表顺序，不重启任何推流进程）
app.MapPost("/api/channels/reorder", async (ChannelOrderRequest request) =>
{
    List<ChannelConfig> previousOrder;
    List<ChannelConfig> reorderedChannels;
    string[] reorderedIds;

    lock (Globals.ConfigLock)
    {
        previousOrder = [.. Globals.Config.Channels];
        if (!ChannelOrdering.TryBuild(
                previousOrder,
                request.ChannelIds,
                out reorderedChannels,
                out string validationError))
        {
            return Results.BadRequest(new { error = validationError });
        }

        reorderedIds = [.. reorderedChannels.Select(channel => channel.Id)];
        bool changed = !previousOrder
            .Select(channel => channel.Id)
            .SequenceEqual(reorderedIds, StringComparer.Ordinal);
        if (!changed)
        {
            return Results.Ok(new { success = true, changed = false, channelIds = reorderedIds });
        }

        Globals.Config.Channels = reorderedChannels;
    }

    if (!await SaveConfigAsync())
    {
        lock (Globals.ConfigLock)
        {
            // 仅当期间没有其它频道操作改写列表时回滚，避免覆盖并发的新增或删除。
            if (Globals.Config.Channels
                .Select(channel => channel.Id)
                .SequenceEqual(reorderedIds, StringComparer.Ordinal))
            {
                Globals.Config.Channels = previousOrder;
            }
        }

        return Results.Json(
            new { error = "频道顺序写入失败，原顺序已保留" },
            statusCode: StatusCodes.Status500InternalServerError);
    }

    return Results.Ok(new { success = true, changed = true, channelIds = reorderedIds });
});

// 5. 删除频道
app.MapDelete("/api/channels/{id}", async (string id) =>
{
    ChannelConfig? removed = null;
    lock (Globals.ConfigLock)
    {
        removed = Globals.Config.Channels.FirstOrDefault(c => c.Id == id);
        if (removed != null)
        {
            Globals.Config.Channels.Remove(removed);
        }
    }

    if (removed != null)
    {
        Globals.Extractors.TryRemove(id, out _);
        Globals.M3u8Cache.TryRemove(id, out _);
        if (Globals.StreamManager != null)
            await Globals.StreamManager.StopAndCleanChannelAsync(id);
        
        lock (Globals.StatusLock)
        {
            var st = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == id);
            if (st != null) Globals.ChannelStatuses.Remove(st);
        }

        await SaveConfigAsync();
        Globals.StreamManager?.NotifyConfigChanged();
        return Results.Ok(new { success = true, message = $"频道 {removed.Name} 已删除" });
    }

    return Results.NotFound(new { error = "未找到指定频道" });
});

// 6. 一键切换频道启用/禁用状态
app.MapPost("/api/channels/{id}/toggle", async (string id) =>
{
    bool newState = false;
    bool enableYouTube;
    lock (Globals.ConfigLock)
    {
        var channel = Globals.Config.Channels.FirstOrDefault(c => c.Id == id);
        if (channel == null)
            return Results.NotFound(new { error = "未找到指定频道" });

        channel.Enable = !channel.Enable;
        newState = channel.Enable;
        enableYouTube = newState && channel.Platform == "youtube";
    }

    await SaveConfigAsync();
    if (enableYouTube && Globals.StreamManager is { } manager)
        await manager.ApplyEditedSourceAsync(id, reopen: false);
    Globals.StreamManager?.NotifyConfigChanged();

    return Results.Ok(new { success = true, id, enable = newState });
});

// 7. 手动重启指定频道流
app.MapPost("/api/channels/{id}/restart", async (string id) =>
{
    var channel = Globals.Config.Channels.FirstOrDefault(c => c.Id == id);
    if (channel == null)
        return Results.NotFound(new { error = "未找到指定频道" });

    if (Globals.StreamManager != null)
        await Globals.StreamManager.RestartChannelAsync(id);

    return Results.Ok(new { success = true, message = $"已触发频道 {channel.Name} 重启" });
});

// 8. 保存指定平台 Cookie (huya, douyu, bilibili) 并自动检测有效性
app.MapPost("/api/cookies", async (CookieProfileRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Key))
        return Results.BadRequest(new { error = "平台类型不能为空" });

    string key = req.Key.Trim().ToLower();
    if (key is not ("huya" or "douyu" or "bilibili" or "youtube"))
    {
        return Results.BadRequest(new { error = "不支持此平台的 Cookie" });
    }

    string cookie = req.Cookie ?? "";
    if (key == "youtube" && !YouTubeExtractor.TryNormalizeCookies(cookie, out cookie, out string jarError))
        return Results.BadRequest(new { error = jarError });
    string previous;
    lock (Globals.ConfigLock)
    {
        previous = Globals.Config.CookieProfiles.GetValueOrDefault(key) ?? "";
        Globals.Config.CookieProfiles[key] = cookie;
        RefreshChannelCookies();
    }

    if (!await SaveConfigAsync())
    {
        lock (Globals.ConfigLock)
        {
            if (Globals.Config.CookieProfiles.GetValueOrDefault(key) == cookie)
                Globals.Config.CookieProfiles[key] = previous;
            RefreshChannelCookies();
        }
        return Results.Problem("Cookie 配置保存失败");
    }
    if (key == "youtube" && Globals.StreamManager is { } manager)
        await manager.ReloadYouTubeChannelsAsync(reopen: previous != cookie);
    Globals.StreamManager?.NotifyConfigChanged();

    // 自动发起一次有效性检测
    var status = await Globals.CheckPlatformCookieAsync(key);

    return Results.Ok(new { success = true, key, configured = !string.IsNullOrWhiteSpace(req.Cookie), status, statuses = Globals.PlatformCookieStatuses });
});

// 9. 清空指定平台 Cookie
app.MapDelete("/api/cookies/{key}", async (string key) =>
{
    string k = (key ?? "").Trim().ToLower();
    string previous;
    lock (Globals.ConfigLock)
    {
        previous = Globals.Config.CookieProfiles.GetValueOrDefault(k) ?? "";
        if (Globals.Config.CookieProfiles.ContainsKey(k))
        {
            Globals.Config.CookieProfiles[k] = "";
            RefreshChannelCookies();
        }
    }

    if (!await SaveConfigAsync())
    {
        lock (Globals.ConfigLock)
        {
            if (Globals.Config.CookieProfiles.GetValueOrDefault(k) == "")
                Globals.Config.CookieProfiles[k] = previous;
            RefreshChannelCookies();
        }
        return Results.Problem("Cookie 配置保存失败");
    }
    Globals.PlatformCookieStatuses[k] = new PlatformCookieStatus
    {
        Platform = k,
        Configured = false,
        IsValid = false,
        Message = "未配置",
        LastChecked = DateTime.Now
    };

    if (k == "youtube" && Globals.StreamManager is { } manager)
        await manager.ReloadYouTubeChannelsAsync(reopen: previous.Length != 0);
    Globals.StreamManager?.NotifyConfigChanged();
    return Results.Ok(new { success = true, message = $"已清空平台 '{k}' 的 Cookie", statuses = Globals.PlatformCookieStatuses });
});

// 10. 手动检测平台 Cookie 有效性
app.MapPost("/api/cookies/verify", async (HttpRequest request) =>
{
    string? platform = request.Query["platform"].ToString()?.Trim()?.ToLower();
    if (string.IsNullOrWhiteSpace(platform) || platform == "all")
    {
        await Globals.CheckAllPlatformCookiesAsync();
        return Results.Ok(new { success = true, statuses = Globals.PlatformCookieStatuses });
    }
    else
    {
        var status = await Globals.CheckPlatformCookieAsync(platform);
        return Results.Ok(new { success = true, status, statuses = Globals.PlatformCookieStatuses });
    }
});

// 11. 获取各平台 Cookie 实时健康状态
app.MapGet("/api/cookies/status", () =>
{
    return Results.Ok(Globals.PlatformCookieStatuses);
});

// 12. 设置/保存自定义局域网主机 IP 或域名
app.MapPost("/api/config/host", async (JsonNode body) =>
{
    string host = body?["customHost"]?.GetValue<string>()?.Trim() ?? "";
    lock (Globals.ConfigLock)
    {
        Globals.Config.CustomHost = host;
    }
    await SaveConfigAsync();
    return Results.Ok(new { success = true, customHost = host });
});

// 播放令牌独立于网页登录会话；新标准地址缩短为 /p/{6位令牌}.m3u。
IResult ServeProtectedM3u(string playbackToken, HttpContext context)
{
    IResult? rejection = GetPlaybackTokenRejection(playbackToken, context, playbackTokenRateLimiter);
    if (rejection != null) return rejection;
    string playbackPrefix = $"/p/{Uri.EscapeDataString(playbackToken)}";
    return BuildM3uResponse(context.Request, context.Response, playbackPrefix);
}

app.MapGet("/p/{playbackToken}.m3u", (string playbackToken, HttpContext context) =>
{
    return ServeProtectedM3u(playbackToken, context);
});

// 保留旧订阅路径，避免已配置的 Jellyfin/IPTV 客户端在升级后断流。
app.MapGet("/p/{playbackToken}/jellyfin.m3u", (string playbackToken, HttpContext context) =>
{
    return ServeProtectedM3u(playbackToken, context);
});

// 仅在管理员关闭令牌鉴权后开放无令牌播放地址。
app.MapGet("/jellyfin.m3u", (HttpContext context) =>
{
    if (IsPlaybackTokenAuthEnabled()) return Results.NotFound();
    return BuildM3uResponse(context.Request, context.Response, "");
});

// 代理并动态重新签名虎牙 HLS 播放列表的端点（HLS 回退路径使用）。
app.MapGet("/huya-source/{channelId}/stream.m3u8", (string channelId, HttpContext ctx) =>
{
    SetNoStoreHeaders(ctx.Response);
    return HuyaPlaylistEndpoint.HandleAsync(channelId, ctx, Globals.HttpClient);
});

// 虎牙 HTTP-FLV 动态签名 302 跳转端点：仅限本机 FFmpeg 调用，零媒体字节中转、命令行不暴露签名。
app.MapGet("/huya-flv/{channelId}", (string channelId, HttpContext ctx) =>
{
    SetNoStoreHeaders(ctx.Response);
    if (!AdminAuthService.IsLoopbackRequest(ctx))
        return Results.NotFound();
    if (!Globals.Extractors.TryGetValue(channelId, out var extractor) ||
        extractor is not HuyaExtractor huyaExtractor ||
        huyaExtractor.SelectedLine is not { HasFlv: true } selected)
        return Results.NotFound("Huya FLV source not available.");
    string freshFlvUrl = huyaExtractor.GetFreshFlvUrl(selected);
    if (string.IsNullOrEmpty(freshFlvUrl))
        return Results.NotFound("Huya FLV source URL unavailable.");
    return Results.Redirect(freshFlvUrl, permanent: false);
});

app.MapGet("/youtube-source/{key}/{track}/{file}", YouTubeLiveInput.HandleAsync);

// 播放器清单跨上游进程保留时间线，FFmpeg 的原始清单仍单独用于健康检查。
async Task<IResult> ServeHlsManifest(string channelId, HttpContext ctx)
{
    SetNoStoreHeaders(ctx.Response);
    bool onDemand;
    lock (Globals.ConfigLock)
    {
        var channel = Globals.Config.Channels.FirstOrDefault(c => c.Id == channelId && c.Enable);
        if (channel == null)
            return Results.NotFound();
        onDemand = StreamManagerService.IsAutoSleepChannel(channel);
    }

    var metrics = Globals.Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
    metrics.M3u8RefreshCount++;
    metrics.LastClientAccess = DateTime.UtcNow;
    string? playlist = Globals.StreamManager is { } manager
        ? await manager.OpenPlaybackAsync(channelId, onDemand, ctx.RequestAborted) : null;

    if (playlist != null) return Results.Content(playlist, "application/vnd.apple.mpegurl");
    ctx.Response.Headers["Retry-After"] = "2";
    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
}

app.MapGet("/p/{playbackToken}/live/{channelId}/stream.m3u8", async (string playbackToken, string channelId, HttpContext ctx) =>
{
    IResult? rejection = GetPlaybackTokenRejection(playbackToken, ctx, playbackTokenRateLimiter);
    return rejection ?? await ServeHlsManifest(channelId, ctx);
});

app.MapGet("/live/{channelId}/stream.m3u8", async (string channelId, HttpContext ctx) =>
{
    if (IsPlaybackTokenAuthEnabled()) return Results.NotFound();
    return await ServeHlsManifest(channelId, ctx);
});

// .ts 分片沿用 M3U/HLS 的同一鉴权模式。
IResult ServeHlsSegment(string channelId, string fileName, HttpContext ctx)
{
    SetNoStoreHeaders(ctx.Response);
    if (string.IsNullOrWhiteSpace(fileName) ||
        fileName.Contains("..", StringComparison.Ordinal) ||
        !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
    {
        return Results.NotFound();
    }

    bool channelEnabled;
    lock (Globals.ConfigLock)
        channelEnabled = Globals.Config.Channels.Any(c => c.Id == channelId && c.Enable);
    if (!channelEnabled) return Results.NotFound();

    string sourceName = fileName + ".ts";
    long clockOffset = 0;
    if (fileName.StartsWith("clock-", StringComparison.Ordinal) || RetryMedia.TryReadPrefix(fileName, out _, out _))
    {
        if (Globals.StreamManager is not { } manager ||
            !manager.TryGetPublishedSegment(channelId, fileName + ".ts", out sourceName, out clockOffset))
            return Results.NotFound();
    }
    if (RetryMedia.TryReadPrefix(sourceName, out var slate, out int prefixLength))
    {
        ReadOnlySpan<char> slotText = sourceName.AsSpan(prefixLength..^3);
        bool hevc = slotText.StartsWith("hevc-", StringComparison.Ordinal);
        bool reorder = slotText.StartsWith("reorder-", StringComparison.Ordinal);
        if (hevc) slotText = slotText[5..];
        if (reorder) slotText = slotText["reorder-".Length..];
        if (!long.TryParse(slotText, NumberStyles.None, CultureInfo.InvariantCulture, out long slot))
            return Results.NotFound();
        var bytes = RetryMedia.GetSegment(slot, hevc, slate, reorder);
        if (clockOffset != 0) TimedTransportStream.Shift(bytes, clockOffset);
        return Results.Bytes(bytes, "video/mp2t");
    }
    string tsPath = Path.Combine(Globals.HLS_FULL_PATH, channelId, sourceName);
    if (!File.Exists(tsPath))
    {
        return Results.NotFound();
    }
    if (clockOffset == 0) return Results.File(tsPath, "video/mp2t");
    return Results.Stream(async output =>
    {
        await using var input = new FileStream(tsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        ctx.Response.ContentLength = input.Length;
        await TimedTransportStream.CopyShiftedAsync(input, output, clockOffset, ctx.RequestAborted);
    }, "video/mp2t");
}

app.MapGet("/p/{playbackToken}/live/{channelId}/{fileName}.ts", (string playbackToken, string channelId, string fileName, HttpContext ctx) =>
{
    IResult? rejection = GetPlaybackTokenRejection(playbackToken, ctx, playbackTokenRateLimiter);
    return rejection ?? ServeHlsSegment(channelId, fileName, ctx);
});

app.MapGet("/live/{channelId}/{fileName}.ts", (string channelId, string fileName, HttpContext ctx) =>
{
    if (IsPlaybackTokenAuthEnabled()) return Results.NotFound();
    return ServeHlsSegment(channelId, fileName, ctx);
});

// GET /api/metrics - 每频道运行指标（无敏感数据）
app.MapGet("/api/metrics", () =>
{
    var channelMetrics = new List<object>();
    List<ChannelConfig> channels;
    string streamingMode;
    lock (Globals.ConfigLock)
    {
        channels = [.. Globals.Config.Channels];
        streamingMode = Globals.Config.StreamingMode;
    }
    lock (Globals.StatusLock)
    {
        foreach (var ch in channels)
        {
            var status = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == ch.Id);
            Globals.Metrics.TryGetValue(ch.Id, out var metrics);
            Globals.LastClientAccessTime.TryGetValue(ch.Id, out var lastAccess);
            long m3u8RefreshCount = 0, probeCount = 0, offlineProbeCount = 0;
            long continuitySignalCount = 0, continuityAnomalyCount = 0;
            int startCount = 0, restartCount = 0, errorCount = 0, continuityRecoveryCount = 0;
            DateTime? lastStateChange = null, lastProbeAt = null, lastErrorAt = null;
            DateTime? lastContinuitySignalAt = null, lastContinuityAnomalyAt = null, lastContinuityRecoveredAt = null;
            string lastRestartReason = "", lastContinuityCategory = "";
            bool continuityDegraded = false, continuityRecoveryInProgress = false, continuityRecoveryPending = false;
            if (metrics != null)
            {
                lock (metrics)
                {
                    m3u8RefreshCount = metrics.M3u8RefreshCount;
                    startCount = metrics.StartCount;
                    restartCount = metrics.RestartCount;
                    errorCount = metrics.ErrorCount;
                    probeCount = metrics.ProbeCount;
                    offlineProbeCount = metrics.OfflineProbeCount;
                    lastStateChange = metrics.LastStateChange;
                    lastProbeAt = metrics.LastProbeAt;
                    lastErrorAt = metrics.LastErrorAt;
                    lastRestartReason = metrics.LastRestartReason;
                    continuitySignalCount = metrics.ContinuitySignalCount;
                    continuityAnomalyCount = metrics.ContinuityAnomalyCount;
                    continuityRecoveryCount = metrics.ContinuityRecoveryCount;
                    continuityDegraded = metrics.ContinuityDegraded;
                    continuityRecoveryInProgress = metrics.ContinuityRecoveryInProgress;
                    continuityRecoveryPending = metrics.ContinuityRecoveryPending;
                    lastContinuitySignalAt = metrics.LastContinuitySignalAt;
                    lastContinuityAnomalyAt = metrics.LastContinuityAnomalyAt;
                    lastContinuityRecoveredAt = metrics.LastContinuityRecoveredAt;
                    lastContinuityCategory = metrics.LastContinuityCategory;
                }
            }
            channelMetrics.Add(new
            {
                id = ch.Id,
                name = ch.Name,
                state = status?.State.ToString() ?? "Unknown",
                m3u8RefreshCount,
                startCount,
                restartCount,
                errorCount,
                probeCount,
                offlineProbeCount,
                lastStateChange,
                lastProbeAt,
                lastErrorAt,
                lastRestartReason,
                continuitySignalCount,
                continuityAnomalyCount,
                continuityRecoveryCount,
                continuityDegraded,
                continuityRecoveryInProgress,
                continuityRecoveryPending,
                lastContinuitySignalAt,
                lastContinuityAnomalyAt,
                lastContinuityRecoveredAt,
                lastContinuityCategory,
                lastClientAccess = lastAccess == default ? (DateTime?)null : lastAccess
            });
        }
    }
    return Results.Json(new
    {
        streamingMode,
        channels = channelMetrics
    });
});

// 健康检查：正常下播属于 idle；FFmpeg 缺失、明确错误或卡死状态会返回 HTTP 503。
app.MapGet("/api/health", BuildHealthResult);
app.MapGet("/api/ready", BuildHealthResult);

Globals.HttpServerStatus = $"服务已启动，管理后台：http://{Globals.LocalIp}:{Globals.HTTP_PORT}（M3U 地址请登录后复制）";

// 仅交互式终端监听回车；Docker 的 stdin=/dev/null 会立即返回 null，绝不能据此停止宿主。
if (interactiveConsole)
{
    _ = Task.Run(async () =>
    {
        string? line = Console.ReadLine();
        if (line != null)
            await app.StopAsync();
    });
}

try
{
#if WINDOWS_TRAY
    await app.RunAsync(windowsTray.ShutdownToken);
#else
    await app.RunAsync();
#endif
}
finally
{
    if (interactiveConsole)
    {
        try { Console.CursorVisible = true; } catch { }
        try { Console.Clear(); } catch { }
    }
    Console.WriteLine("服务器已停止。");
}
#if WINDOWS_TRAY
}
catch (OperationCanceledException) when (windowsTray.ShutdownToken.IsCancellationRequested)
{
    // 启动期间点击退出也使用相同的宿主清理路径。
}
catch (Exception ex)
{
    Environment.ExitCode = 1;
    WindowsTrayHost.ShowError($"服务无法运行：\n{ex.Message}");
}
#endif

// -------------------------------------------------------------
// Helper Methods (Local Functions for Top-Level Statements)
// -------------------------------------------------------------
static async Task<bool> LoadConfigAsync()
{
    string configPath = Path.Combine(AppContext.BaseDirectory, Globals.CONFIG_FILE_NAME);
    if (!File.Exists(configPath))
    {
        string examplePath = Path.Combine(AppContext.BaseDirectory, "config.example.json");
        if (File.Exists(examplePath))
        {
            try
            {
                File.Copy(examplePath, configPath);
                Console.WriteLine($"已为您自动从模板创建 {Globals.CONFIG_FILE_NAME}，请根据需要修改配置。");
            }
            catch { }
        }
    }

    if (!File.Exists(configPath))
    {
        Console.WriteLine($"错误：未在程序目录中找到 {Globals.CONFIG_FILE_NAME}！");
        return false;
    }

    try
    {
        string jsonString = await File.ReadAllTextAsync(configPath, Encoding.UTF8);
        lock (Globals.ConfigLock)
        {
            Globals.Config = JsonSerializer.Deserialize<AppConfig>(
                jsonString,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
            ) ?? new AppConfig();

            RefreshChannelCookies();
        }

        lock (Globals.StatusLock)
        {
            Globals.ChannelStatuses.Clear();
            foreach (var channel in Globals.Config.Channels)
            {
                bool sleeping = channel.Enable && StreamManagerService.IsAutoSleepChannel(channel);
                Globals.ChannelStatuses.Add(new ChannelStatus 
                { 
                    Id = channel.Id, 
                    Name = channel.Name,
                    Message = sleeping ? "休眠中" : channel.Enable ? "检测中..." : "已禁用",
                    State = sleeping ? ChannelState.Sleeping : channel.Enable ? ChannelState.Checking : ChannelState.Disabled,
                    Color = ConsoleColor.DarkGray
                });
            }
        }

        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"读取或解析 {Globals.CONFIG_FILE_NAME} 失败: {ex.Message}");
        return false;
    }
}

static async Task<bool> SaveConfigAsync()
{
    // Take the snapshot after acquiring the writer: an older simultaneous save must not
    // overwrite a newly imported (or deleted) credential.
    await Globals.ConfigWriteGate.WaitAsync();
    try
    {
        string configPath = Path.Combine(AppContext.BaseDirectory, Globals.CONFIG_FILE_NAME);
        string jsonString;
        lock (Globals.ConfigLock)
        {
            var options = new JsonSerializerOptions 
            { 
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            jsonString = JsonSerializer.Serialize(Globals.Config, options);
        }

        await File.WriteAllTextAsync(configPath, jsonString, Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                configPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[保存配置错误] {ex.Message}");
        return false;
    }
    finally { Globals.ConfigWriteGate.Release(); }
}

static bool IsYouTubeAddress(string? url) =>
    Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
    uri.Host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be" or "www.youtu.be";

static void RefreshChannelCookies()
{
    if (Globals.Config.CookieProfiles == null)
        Globals.Config.CookieProfiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // 固化三家平台默认 key
    if (!Globals.Config.CookieProfiles.ContainsKey("huya")) Globals.Config.CookieProfiles["huya"] = "";
    if (!Globals.Config.CookieProfiles.ContainsKey("douyu")) Globals.Config.CookieProfiles["douyu"] = "";
    if (!Globals.Config.CookieProfiles.ContainsKey("bilibili")) Globals.Config.CookieProfiles["bilibili"] = "";
    Globals.Config.CookieProfiles.TryAdd("youtube", "");

    // 过滤掉默认模板残留的占位提示文字
    Func<string?, string> cleanCookieStr = (str) =>
    {
        if (string.IsNullOrWhiteSpace(str)) return "";
        if (str.Contains("这里粘贴") || str.Contains("示例") || str.Trim().Length < 5) return "";
        return str.Trim();
    };

    if (Globals.Config.CookieProfiles.TryGetValue("huya_main", out var oldHuya) && string.IsNullOrEmpty(Globals.Config.CookieProfiles["huya"]))
        Globals.Config.CookieProfiles["huya"] = cleanCookieStr(oldHuya);
    if (Globals.Config.CookieProfiles.TryGetValue("bilibili_main", out var oldBili) && string.IsNullOrEmpty(Globals.Config.CookieProfiles["bilibili"]))
        Globals.Config.CookieProfiles["bilibili"] = cleanCookieStr(oldBili);
    if (Globals.Config.CookieProfiles.TryGetValue("douyu_main", out var oldDouyu) && string.IsNullOrEmpty(Globals.Config.CookieProfiles["douyu"]))
        Globals.Config.CookieProfiles["douyu"] = cleanCookieStr(oldDouyu);

    Globals.Config.CookieProfiles["huya"] = cleanCookieStr(Globals.Config.CookieProfiles["huya"]);
    Globals.Config.CookieProfiles["douyu"] = cleanCookieStr(Globals.Config.CookieProfiles["douyu"]);
    Globals.Config.CookieProfiles["bilibili"] = cleanCookieStr(Globals.Config.CookieProfiles["bilibili"]);

    // 移除旧格式 key 避免冗余
    Globals.Config.CookieProfiles.Remove("huya_main");
    Globals.Config.CookieProfiles.Remove("douyu_main");
    Globals.Config.CookieProfiles.Remove("bilibili_main");

    foreach (var channel in Globals.Config.Channels)
    {
        string platformKey = (channel.Platform ?? "").Trim().ToLower();
        if (string.IsNullOrEmpty(platformKey))
        {
            if (IsYouTubeAddress(channel.Url)) platformKey = "youtube";
            else if (channel.Url?.Contains("huya.com") == true) platformKey = "huya";
            else if (channel.Url?.Contains("douyu.com") == true) platformKey = "douyu";
            else if (channel.Url?.Contains("bilibili.com") == true || channel.Url?.Contains("b23.tv") == true) platformKey = "bilibili";
            else platformKey = "huya";
        }

        channel.Platform = platformKey;
        channel.CookieProfileKey = platformKey;

        if (Globals.Config.CookieProfiles.TryGetValue(platformKey, out var cookieString) && !string.IsNullOrWhiteSpace(cookieString))
        {
            channel.Cookies = cookieString;
        }
        else
        {
            channel.Cookies = "";
        }
    }
}

static string ResolveEffectiveBaseUrl(HttpRequest request)
{
    // 1. 如果用户在配置中显式设置了 CustomHost (如 192.168.10.2 或 192.168.10.2:9898)
    lock (Globals.ConfigLock)
    {
        if (!string.IsNullOrWhiteSpace(Globals.Config.CustomHost))
        {
            string custom = Globals.Config.CustomHost.Trim();
            if (!custom.Contains(':'))
            {
                int port = request.Host.Port ?? Globals.HTTP_PORT;
                custom = $"{custom}:{port}";
            }
            string scheme = string.IsNullOrEmpty(request.Scheme) ? "http" : request.Scheme;
            return $"{scheme}://{custom}";
        }
    }

    // 2. 检查环境变量 HOST_IP / GATEWAY_HOST
    string? envHost = Environment.GetEnvironmentVariable("HOST_IP") ?? Environment.GetEnvironmentVariable("GATEWAY_HOST");
    if (!string.IsNullOrWhiteSpace(envHost))
    {
        string custom = envHost.Trim();
        if (!custom.Contains(':'))
        {
            int port = request.Host.Port ?? Globals.HTTP_PORT;
            custom = $"{custom}:{port}";
        }
        string scheme = string.IsNullOrEmpty(request.Scheme) ? "http" : request.Scheme;
        return $"{scheme}://{custom}";
    }

    // 3. 动态检测：如果请求来自于真实的局域网 IP / 域名 (非 localhost / 127.0.0.1 / 172.x)
    string reqHost = request.Host.Host;
    if (!string.IsNullOrEmpty(reqHost) &&
        !reqHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
        !reqHost.Equals("127.0.0.1") &&
        !reqHost.Equals("::1") &&
        !reqHost.StartsWith("172."))
    {
        string scheme = string.IsNullOrEmpty(request.Scheme) ? "http" : request.Scheme;
        return $"{scheme}://{request.Host.Value}";
    }

    // 4. 回退检查 LocalIp (如果非 127 / 172)
    if (!string.IsNullOrEmpty(Globals.LocalIp) && !Globals.LocalIp.StartsWith("127.") && !Globals.LocalIp.StartsWith("172."))
    {
        string scheme = string.IsNullOrEmpty(request.Scheme) ? "http" : request.Scheme;
        return $"{scheme}://{Globals.LocalIp}:{Globals.HTTP_PORT}";
    }

    // 5. 默认返回请求自带 Host
    string fallbackScheme = string.IsNullOrEmpty(request.Scheme) ? "http" : request.Scheme;
    string fallbackHost = request.Host.HasValue ? request.Host.Value : $"{Globals.LocalIp}:{Globals.HTTP_PORT}";
    return $"{fallbackScheme}://{fallbackHost}";
}

static string GetLocalIPAddress()
{
    string? envIp = Environment.GetEnvironmentVariable("HOST_IP") 
        ?? Environment.GetEnvironmentVariable("GATEWAY_HOST")
        ?? Environment.GetEnvironmentVariable("SERVER_IP");
    if (!string.IsNullOrWhiteSpace(envIp))
    {
        return envIp.Trim();
    }

    try
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, 0);
        socket.Connect("114.114.114.114", 65530);
        if (socket.LocalEndPoint is IPEndPoint endPoint)
        {
            return endPoint.Address.ToString();
        }
        return "127.0.0.1";
    }
    catch
    {
        return "127.0.0.1";
    }
}

static IResult BuildHealthResult()
{
    int streaming = 0, idle = 0, disabled = 0, transitional = 0, error = 0, stuck = 0;
    int continuityDegraded = 0, continuityRecovering = 0, continuityPending = 0;
    long continuitySignals = 0, continuityAnomalies = 0, continuityRecoveries = 0;
    DateTime? lastContinuityAnomalyAt = null;
    HashSet<string> enabledIds;
    lock (Globals.ConfigLock)
        enabledIds = Globals.Config.Channels.Where(c => c.Enable).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);

    lock (Globals.StatusLock)
    {
        foreach (var status in Globals.ChannelStatuses)
        {
            if (!enabledIds.Contains(status.Id) || status.State == ChannelState.Disabled)
            {
                disabled++;
                continue;
            }

            switch (status.State)
            {
                case ChannelState.Streaming:
                    streaming++;
                    break;
                case ChannelState.Ready:
                case ChannelState.Sleeping:
                case ChannelState.Offline:
                case ChannelState.Ended:
                    idle++;
                    break;
                case ChannelState.Starting:
                case ChannelState.Checking:
                case ChannelState.Restarting:
                case ChannelState.Stopping:
                    transitional++;
                    if (Globals.Metrics.TryGetValue(status.Id, out var metrics) &&
                        metrics.LastStateChange.HasValue &&
                        DateTime.UtcNow - metrics.LastStateChange.Value > TimeSpan.FromSeconds(60))
                        stuck++;
                    break;
                case ChannelState.Error:
                default:
                    error++;
                    break;
            }
        }
    }

    foreach (string channelId in enabledIds)
    {
        if (!Globals.Metrics.TryGetValue(channelId, out var metrics)) continue;
        lock (metrics)
        {
            continuitySignals += metrics.ContinuitySignalCount;
            continuityAnomalies += metrics.ContinuityAnomalyCount;
            continuityRecoveries += metrics.ContinuityRecoveryCount;
            if (metrics.LastContinuityAnomalyAt.HasValue &&
                (!lastContinuityAnomalyAt.HasValue || metrics.LastContinuityAnomalyAt > lastContinuityAnomalyAt))
                lastContinuityAnomalyAt = metrics.LastContinuityAnomalyAt;

            bool recentUnrecoveredAnomaly = metrics.ContinuityDegraded &&
                metrics.LastContinuityAnomalyAt.HasValue &&
                DateTime.UtcNow - metrics.LastContinuityAnomalyAt.Value <=
                    TimeSpan.FromSeconds(Globals.MEDIA_CONTINUITY_DEGRADED_SECONDS);
            if (metrics.ContinuityRecoveryPending)
            {
                continuityPending++;
                continuityDegraded++;
            }
            else if (metrics.ContinuityRecoveryInProgress)
            {
                continuityRecovering++;
                continuityDegraded++;
            }
            else if (recentUnrecoveredAnomaly)
            {
                continuityDegraded++;
            }
        }
    }

    bool ffmpegAvailable = StreamManagerService.IsFfmpegAvailable;
    bool healthy = ffmpegAvailable && error == 0 && stuck == 0 && continuityDegraded == 0;
    return Results.Json(new
    {
        version = Globals.APP_VERSION,
        status = healthy ? "healthy" : "degraded",
        ffmpegAvailable,
        streaming,
        idle,
        disabled,
        transitional,
        error,
        stuck,
        mediaContinuity = new
        {
            status = continuityDegraded == 0 ? "healthy" : "degraded",
            degraded = continuityDegraded,
            recovering = continuityRecovering,
            pending = continuityPending,
            signalCount = continuitySignals,
            anomalyCount = continuityAnomalies,
            autoRecoveryCount = continuityRecoveries,
            lastAnomalyAt = lastContinuityAnomalyAt
        },
        uptime = (int)(DateTime.UtcNow - Globals.StartTimeUtc).TotalSeconds
    }, statusCode: healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
}

static void SetNoStoreHeaders(HttpResponse response)
{
    response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
    response.Headers["Pragma"] = "no-cache";
    response.Headers["Expires"] = "0";
}

static IResult BuildM3uResponse(HttpRequest request, HttpResponse response, string playbackPrefix)
{
    SetNoStoreHeaders(response);
    string effectiveBaseUrl = ResolveEffectiveBaseUrl(request);
    var m3uContent = new StringBuilder("#EXTM3U\n");

    lock (Globals.ConfigLock)
    {
        foreach (var channel in Globals.Config.Channels)
        {
            if (!channel.Enable) continue;
            m3uContent.AppendLine($"#EXTINF:-1 tvg-name=\"{channel.Name}\" tvg-id=\"{channel.Id}\" group-title=\"{channel.Platform}\",{channel.Name}");
            m3uContent.AppendLine($"{effectiveBaseUrl}{playbackPrefix}/live/{channel.Id}/stream.m3u8");
        }
    }

    return Results.Content(m3uContent.ToString(), "application/x-mpegURL");
}

static bool IsPlaybackTokenAuthEnabled()
{
    lock (Globals.ConfigLock)
        return Globals.Config.PlaybackTokenAuthEnabled;
}

static IResult? GetPlaybackTokenRejection(
    string? token,
    HttpContext context,
    PlaybackTokenRateLimiter rateLimiter)
{
    if (!IsPlaybackTokenAuthEnabled()) return null;

    string tokenHash;
    lock (Globals.ConfigLock)
        tokenHash = Globals.Config.PlaybackTokenHash ?? "";

    string clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    bool valid = rateLimiter.TryValidate(token, tokenHash, clientKey, out bool rateLimited, out TimeSpan retryAfter);
    if (valid) return null;

    SetNoStoreHeaders(context.Response);
    if (rateLimited)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers["Retry-After"] = seconds.ToString();
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    return Results.NotFound();
}

static bool IsFreshNonEmptyFile(string path, TimeSpan maxAge)
{
    try
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length > 0 && DateTime.UtcNow - file.LastWriteTimeUtc <= maxAge;
    }
    catch
    {
        return false;
    }
}

static void ShowError(string message)
{
#if WINDOWS_TRAY
    WindowsTrayHost.ShowError(message);
#else
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"\n{message}");
    Console.ResetColor();
    if (!Console.IsInputRedirected)
    {
        Console.WriteLine("按任意键退出...");
        Console.ReadKey();
    }
#endif
}

// -------------------------------------------------------------
// Management Web UI
// -------------------------------------------------------------
internal static class ManagementStaticFiles
{
    internal static void Configure(IApplicationBuilder app)
    {
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = response =>
            {
                if (response.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                    response.Context.Response.Headers.CacheControl = "no-cache";
            }
        });
    }
}

// -------------------------------------------------------------
// Models
// -------------------------------------------------------------
/// <summary>频道流推状态机枚举</summary>
public enum ChannelState
{
    /// <summary>频道已禁用</summary>
    Disabled,
    /// <summary>未开播：主播离线</summary>
    Offline,
    /// <summary>已开播：主播在线，待机中（无客户端连接，零媒体流量消耗）</summary>
    Ready,
    /// <summary>启动中：客户端请求连接，正在启动 FFmpeg</summary>
    Starting,
    /// <summary>推流中：客户端正在观看，FFmpeg 正常推流</summary>
    Streaming,
    /// <summary>正在停止 FFmpeg</summary>
    Stopping,
    /// <summary>正在重连恢复</summary>
    Restarting,
    /// <summary>异常状态（Cookie失效或无法解析）</summary>
    Error,
    /// <summary>等待平台首次确认频道是否开播</summary>
    Checking,
    /// <summary>此固定场次已经结束。</summary>
    Ended,
    Sleeping
}

public class AppConfig
{
    public string CustomHost { get; set; } = "";
    /// <summary>管理员密码的 PBKDF2-SHA256 自包含哈希；永不通过管理 API 返回。</summary>
    public string AdminPasswordHash { get; set; } = "";
    /// <summary>独立播放令牌的 SHA-256 摘要，用于固定时间校验公开播放路径。</summary>
    public string PlaybackTokenHash { get; set; } = "";
    /// <summary>播放令牌的 AES-256-GCM 密文，仅用于登录后恢复订阅地址；原文不落盘。</summary>
    public string PlaybackTokenEncrypted { get; set; } = "";
    /// <summary>是否要求 M3U、HLS 与分片路径携带播放令牌；旧配置缺省为启用。</summary>
    public bool PlaybackTokenAuthEnabled { get; set; } = true;
    /// <summary>推流模式：AlwaysOn（始终推流，默认）或 OnDemand（按需推流，无人观看时停止 FFmpeg）</summary>
    public string StreamingMode { get; set; } = "AlwaysOn";
    /// <summary>OnDemand 模式：最后一次 m3u8 请求后多久无新请求则停止 FFmpeg（秒），默认 300 秒</summary>
    public int IdleTimeoutSeconds { get; set; } = 300;
    /// <summary>OnDemand 模式：启动 FFmpeg 后等待 m3u8 生成的超时时间（秒），默认 30 秒</summary>
    public int StartupTimeoutSeconds { get; set; } = 30;
    /// <summary>OnDemand 模式：应用启动时预热的频道 ID 列表（提前启动 FFmpeg）</summary>
    public List<string> PrewarmEnabledChannels { get; set; } = [];
    public List<ChannelConfig> Channels { get; set; } = [];
    public Dictionary<string, string> CookieProfiles { get; set; } = [];
}

public class ChannelConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Quality { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TitleFilter
    {
        get;
        set => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
    // Runtime copy from CookieProfiles; never include it in channel JSON or API responses.
    [System.Text.Json.Serialization.JsonIgnore]
    public string Cookies { get; set; } = string.Empty;
    public string? CookieProfileKey { get; set; }
    public bool Enable { get; set; } = true;
    public bool AutoSleep { get; set; } = false;
}

public sealed class ChannelOrderRequest
{
    public List<string>? ChannelIds { get; set; }
}

internal static class ChannelOrdering
{
    internal static bool TryBuild(
        IReadOnlyList<ChannelConfig> currentChannels,
        IReadOnlyList<string>? requestedIds,
        out List<ChannelConfig> reorderedChannels,
        out string error)
    {
        reorderedChannels = [];
        error = string.Empty;

        if (requestedIds == null)
        {
            error = "频道顺序不能为空";
            return false;
        }

        if (requestedIds.Count != currentChannels.Count)
        {
            error = "排序请求必须包含全部频道，且不能增加或遗漏频道";
            return false;
        }

        var channelsById = new Dictionary<string, ChannelConfig>(StringComparer.Ordinal);
        foreach (ChannelConfig channel in currentChannels)
        {
            if (string.IsNullOrWhiteSpace(channel.Id) || !channelsById.TryAdd(channel.Id, channel))
            {
                error = "当前频道配置包含空 ID 或重复 ID，无法安全排序";
                return false;
            }
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? channelId in requestedIds)
        {
            if (string.IsNullOrWhiteSpace(channelId))
            {
                error = "排序请求包含空频道 ID";
                reorderedChannels = [];
                return false;
            }

            if (!seenIds.Add(channelId))
            {
                error = "排序请求包含重复频道 ID";
                reorderedChannels = [];
                return false;
            }

            if (!channelsById.TryGetValue(channelId, out ChannelConfig? channel))
            {
                error = "排序请求包含不存在的频道";
                reorderedChannels = [];
                return false;
            }

            reorderedChannels.Add(channel);
        }

        return true;
    }
}

public class ChannelStatus
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Message { get; set; } = "检测中...";
    public ConsoleColor Color { get; set; } = ConsoleColor.DarkGray;
    public int RetryCount { get; set; } = 0;
    // 状态机相关
    public ChannelState State { get; set; } = ChannelState.Checking;
}

public class CookieProfileRequest
{
    public string Key { get; set; } = string.Empty;
    public string? Cookie { get; set; }
}

// -------------------------------------------------------------
// Globals & Constants
// -------------------------------------------------------------
public sealed class HlsMediaPlaylistSnapshot
{
    public long? MediaSequence { get; init; }
    public List<string> SegmentIdentities { get; init; } = [];
    public List<int> DiscontinuitySegmentIndexes { get; init; } = [];
    public bool HasDiscontinuity => DiscontinuitySegmentIndexes.Count > 0;
    public bool HasLeadingDiscontinuity => DiscontinuitySegmentIndexes.Contains(0);
}

public sealed class HlsContinuityAssessment
{
    public static readonly HlsContinuityAssessment Continuous = new();
    public bool RequiresDiscontinuity { get; init; }
    public bool RequiresImmediateRecovery { get; init; }
    public string Category { get; init; } = "continuous";
    public int SkippedSegments { get; init; }
    public long? PreviousSequence { get; init; }
    public long? CurrentSequence { get; init; }
    public string Detail { get; init; } = "";
}

/// <summary>
/// 仅比较媒体序列和去除 CDN 主机、查询签名后的分片身份。Huya 每次重新签名都会改变 host/query，
/// 这些变化本身不能被视为断流。
/// </summary>
public static class HlsPlaylistContinuity
{
    private const string MediaSequencePrefix = "#EXT-X-MEDIA-SEQUENCE:";

    public static HlsMediaPlaylistSnapshot Parse(string playlist, Uri playlistUri)
    {
        long? mediaSequence = null;
        bool pendingDiscontinuity = false;
        var segments = new List<string>();
        var discontinuityIndexes = new List<int>();

        foreach (string rawLine in playlist.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.StartsWith(MediaSequencePrefix, StringComparison.OrdinalIgnoreCase))
            {
                string value = line[MediaSequencePrefix.Length..].Trim();
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) && parsed >= 0)
                    mediaSequence = parsed;
                continue;
            }

            if (line.Equals("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
            {
                pendingDiscontinuity = true;
                continue;
            }

            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (pendingDiscontinuity)
            {
                discontinuityIndexes.Add(segments.Count);
                pendingDiscontinuity = false;
            }
            segments.Add(NormalizeSegmentIdentity(line, playlistUri));
        }

        return new HlsMediaPlaylistSnapshot
        {
            MediaSequence = mediaSequence,
            SegmentIdentities = segments,
            DiscontinuitySegmentIndexes = discontinuityIndexes
        };
    }

    public static HlsContinuityAssessment Compare(
        HlsMediaPlaylistSnapshot? previous,
        HlsMediaPlaylistSnapshot current)
    {
        if (previous == null || previous.SegmentIdentities.Count == 0 || current.SegmentIdentities.Count == 0)
            return HlsContinuityAssessment.Continuous;

        // 上游已经明确标出切换边界时，FFmpeg 能安全重置解码时间线，不重复插入也不触发自愈。
        if (current.HasLeadingDiscontinuity)
            return HlsContinuityAssessment.Continuous;

        if (previous.MediaSequence.HasValue && current.MediaSequence.HasValue)
        {
            long previousStart = previous.MediaSequence.Value;
            long currentStart = current.MediaSequence.Value;
            long previousEnd = SafeSequenceEnd(previousStart, previous.SegmentIdentities.Count);
            long currentEnd = SafeSequenceEnd(currentStart, current.SegmentIdentities.Count);

            if (currentStart < previousStart)
            {
                return BuildAssessment(
                    "sequence-regression", previousStart, currentStart, 0, immediate: true,
                    $"media sequence regressed from {previousStart} to {currentStart}");
            }

            if (currentStart > previousEnd)
            {
                long skippedLong = Math.Max(0, currentStart - previousEnd - 1);
                int skipped = skippedLong > int.MaxValue ? int.MaxValue : (int)skippedLong;
                // 短直播窗口在一次较慢轮询后可能恰好从 previousEnd+1 开始；媒体序号仍严格连续，
                // 此时没有丢段，不能插入伪 discontinuity，更不能累计成自动重启。
                if (skipped == 0)
                    return HlsContinuityAssessment.Continuous;
                return BuildAssessment(
                    "sequence-gap",
                    previousStart,
                    currentStart,
                    skipped,
                    immediate: false,
                    $"media sequence skipped {skipped} segment(s) after previous window");
            }

            long overlapStart = Math.Max(previousStart, currentStart);
            long overlapEnd = Math.Min(previousEnd, currentEnd);
            int comparable = 0;
            int identityMatches = 0;
            for (long sequence = overlapStart; ; sequence++)
            {
                int previousIndex = (int)(sequence - previousStart);
                int currentIndex = (int)(sequence - currentStart);
                if (previousIndex >= 0 && previousIndex < previous.SegmentIdentities.Count &&
                    currentIndex >= 0 && currentIndex < current.SegmentIdentities.Count)
                {
                    comparable++;
                    if (string.Equals(
                        previous.SegmentIdentities[previousIndex],
                        current.SegmentIdentities[currentIndex],
                        StringComparison.OrdinalIgnoreCase))
                        identityMatches++;
                }

                // overlapEnd 可能是 long.MaxValue；显式退出，避免 sequence++ 溢出后无限循环。
                if (sequence == overlapEnd) break;
            }

            if (comparable > 0 && identityMatches == 0)
            {
                return BuildAssessment(
                    "segment-identity-change", previousStart, currentStart, 0, immediate: false,
                    $"{comparable} overlapping media sequence(s) changed segment identity");
            }

            return HlsContinuityAssessment.Continuous;
        }

        var previousIds = previous.SegmentIdentities.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!current.SegmentIdentities.Any(previousIds.Contains))
        {
            return BuildAssessment(
                "lost-overlap-unsequenced", previous.MediaSequence, current.MediaSequence, 0, immediate: false,
                "unsequenced media playlists lost all segment overlap");
        }

        return HlsContinuityAssessment.Continuous;
    }

    public static string InsertLeadingDiscontinuity(string playlist)
    {
        if (HasLeadingDiscontinuityTag(playlist))
            return playlist;

        string[] lines = playlist.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        var output = new List<string>(lines.Length + 1);
        bool inserted = false;
        foreach (string line in lines)
        {
            if (!inserted && line.TrimStart().StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                output.Add("#EXT-X-DISCONTINUITY");
                inserted = true;
            }
            output.Add(line);
        }

        if (!inserted)
            return playlist;
        return string.Join('\n', output);
    }

    private static bool HasLeadingDiscontinuityTag(string playlist)
    {
        bool sawDiscontinuity = false;
        foreach (string rawLine in playlist.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
        {
            string line = rawLine.Trim();
            if (line.Equals("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
            {
                sawDiscontinuity = true;
                continue;
            }
            if (line.Length > 0 && !line.StartsWith('#'))
                return sawDiscontinuity;
        }
        return false;
    }

    private static HlsContinuityAssessment BuildAssessment(
        string category,
        long? previousSequence,
        long? currentSequence,
        int skipped,
        bool immediate,
        string detail) => new()
    {
        RequiresDiscontinuity = true,
        RequiresImmediateRecovery = immediate,
        Category = category,
        SkippedSegments = skipped,
        PreviousSequence = previousSequence,
        CurrentSequence = currentSequence,
        Detail = detail
    };

    private static long SafeSequenceEnd(long start, int count)
    {
        long increment = Math.Max(0, count - 1);
        return start > long.MaxValue - increment ? long.MaxValue : start + increment;
    }

    private static string NormalizeSegmentIdentity(string reference, Uri playlistUri)
    {
        string path = reference.Split('?', 2)[0];
        if (Uri.TryCreate(playlistUri, reference, out var resolved) &&
            (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
            path = resolved.AbsolutePath;

        string fileName = Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar));
        string identity = string.IsNullOrWhiteSpace(fileName) ? path : fileName;
        try { identity = Uri.UnescapeDataString(identity); } catch { }
        return identity.Trim().ToLowerInvariant();
    }
}

public enum MediaFaultKind
{
    HuyaContinuity,
    TimestampDiscontinuity,
    NonMonotonicDts,
    SegmentSkip,
    TransportFailure
}

public sealed record MediaFaultSignal(
    string ChannelId,
    string SessionId,
    int ProcessId,
    DateTime OccurredAtUtc,
    MediaFaultKind Kind,
    string Category,
    string Detail,
    bool RequiresImmediateRecovery,
    int Weight = 1,
    string? SegmentIdentity = null,
    long RouteGeneration = 0,
    bool ExpiredFromPlaylist = false,
    bool FinalSegmentLoss = false);

public class M3u8CacheEntry
{
    internal HuyaPlaylistWindow? HuyaWindow { get; init; }
    internal HuyaPlaylistWindow.ForwardCandidate? HuyaForwardCandidate { get; set; }
    internal HuyaPlaylistHistory? HuyaHistory { get; init; }
    internal Uri? PinnedChildUri { get; init; }
    internal string? PinnedLineKey { get; init; }
    internal DateTime PinnedAtUtc { get; init; }
    internal bool RejectedWindowReported { get; set; }
    internal DateTime LastPlaylistLogUtc { get; init; }
    public string Content { get; set; } = "";
    public string RawContent { get; set; } = "";
    public string PreviousContent { get; set; } = "";
    public string PreviousRawContent { get; set; } = "";
    public string FaultContent { get; set; } = "";
    public string FaultRawContent { get; set; } = "";
    public string FaultPreviousContent { get; set; } = "";
    public string FaultPreviousRawContent { get; set; } = "";
    public string PlaylistUri { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public HlsMediaPlaylistSnapshot? Snapshot { get; set; }
}

/// <summary>每频道的运行指标（无敏感数据）</summary>
public class ChannelMetrics
{
    public long M3u8RefreshCount { get; set; } = 0;
    public int StartCount { get; set; } = 0;
    public int RestartCount { get; set; } = 0;
    public int ErrorCount { get; set; } = 0;
    public long ProbeCount { get; set; } = 0;
    public long OfflineProbeCount { get; set; } = 0;
    public DateTime? LastStateChange { get; set; }
    public DateTime? LastClientAccess { get; set; }
    public DateTime? LastProbeAt { get; set; }
    public DateTime? LastErrorAt { get; set; }
    public string LastRestartReason { get; set; } = "";
    public long ContinuitySignalCount { get; set; } = 0;
    public long ContinuityAnomalyCount { get; set; } = 0;
    public int ContinuityRecoveryCount { get; set; } = 0;
    public DateTime? LastContinuitySignalAt { get; set; }
    public DateTime? LastContinuityAnomalyAt { get; set; }
    public DateTime? LastContinuityRecoveredAt { get; set; }
    public string LastContinuityCategory { get; set; } = "";
    public string LastContinuityDetail { get; set; } = "";
    public bool ContinuityDegraded { get; set; }
    public bool ContinuityRecoveryInProgress { get; set; }
    public bool ContinuityRecoveryPending { get; set; }
    public string ContinuityRecoverySessionId { get; set; } = "";
    public string ContinuityPendingSessionId { get; set; } = "";
    public DateTime? ContinuityRecoveryStartedAt { get; set; }
    public DateTime? ContinuityPendingUntil { get; set; }
}

public static class Globals
{
    public const string APP_VERSION = "v2.0.0";
    public const int HTTP_PORT = 9898;
    public const string HLS_DIR = "hls_stream";
    public const int HLS_MANIFEST_FRESH_SECONDS = 30;
    public const int HLS_SEGMENT_RETENTION_SECONDS = 120;
    public const double HUYA_M3U8_CACHE_TTL_SECONDS = 1.5;
    public const double HUYA_STALE_CACHE_MAX_SECONDS = 6;
    public const int MEDIA_CONTINUITY_DEGRADED_SECONDS = 120;
    public static readonly string HLS_FULL_PATH = Path.Combine(AppContext.BaseDirectory, HLS_DIR);
    public const string CONFIG_FILE_NAME = "config.json";
    
    public static readonly DateTime StartTimeUtc = DateTime.UtcNow;
    public static AppConfig Config = new();
    public static readonly object ConfigLock = new();
    internal static readonly SemaphoreSlim ConfigWriteGate = new(1, 1);
    public static List<ChannelStatus> ChannelStatuses = [];
    public static readonly object StatusLock = new();
    public static string HttpServerStatus = "HTTP 服务器正在启动...";
    public static string LocalIp = "127.0.0.1";
    public static readonly ConcurrentDictionary<string, BaseExtractor> Extractors = new();

    // 【资源优化】使用共享的长连接 HttpClient，配置连接生命周期和空闲超时
    public static readonly HttpClient HttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 6,
        ConnectTimeout = TimeSpan.FromSeconds(8)
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public static readonly ConcurrentDictionary<string, M3u8CacheEntry> M3u8Cache = new();
    public static readonly ConcurrentDictionary<string, SemaphoreSlim> HuyaRefreshLocks = new();
    public static readonly ConcurrentDictionary<string, PlatformCookieStatus> PlatformCookieStatuses = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(string Platform, string Cookie), Task<PlatformCookieStatus>> PendingCookieChecks = new();

    // 【OnDemand】每个频道最后一次 m3u8 请求时间，用于判断是否进入空闲
    public static readonly ConcurrentDictionary<string, DateTime> LastClientAccessTime = new();

    // 每频道运行指标
    public static readonly ConcurrentDictionary<string, ChannelMetrics> Metrics = new();

    public static StreamManagerService? StreamManager;

    public static void UpdateStatus(string channelId, string message, ConsoleColor color, bool incrementRetry = false)
    {
        lock (StatusLock)
        {
            var status = ChannelStatuses.FirstOrDefault(c => c.Id == channelId);
            if (status != null)
            {
                status.Message = message;
                status.Color = color;
                if (incrementRetry) status.RetryCount++;
            }
        }
    }

    public static void UpdateState(string channelId, ChannelState newState)
    {
        bool changed = false;
        lock (StatusLock)
        {
            var status = ChannelStatuses.FirstOrDefault(c => c.Id == channelId);
            if (status != null && status.State != newState)
            {
                status.State = newState;
                changed = true;
            }
        }
        if (changed)
        {
            var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
            lock (metrics) metrics.LastStateChange = DateTime.UtcNow;
        }
    }

    public static void RecordProbe(string channelId, bool offline = false)
    {
        var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
        lock (metrics)
        {
            metrics.ProbeCount++;
            if (offline) metrics.OfflineProbeCount++;
            metrics.LastProbeAt = DateTime.UtcNow;
        }
    }

    public static void RecordError(string channelId)
    {
        var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
        lock (metrics)
        {
            metrics.ErrorCount++;
            metrics.LastErrorAt = DateTime.UtcNow;
        }
    }

    public static void RecordRestart(string channelId, string reason)
    {
        var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
        lock (metrics)
        {
            metrics.RestartCount++;
            metrics.LastRestartReason = reason;
        }
    }

    public static void RecordContinuitySignal(string channelId, string category)
    {
        var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
        lock (metrics)
        {
            metrics.ContinuitySignalCount++;
            metrics.LastContinuitySignalAt = DateTime.UtcNow;
            metrics.LastContinuityCategory = category;
        }
    }

    public static void RecordContinuityAnomaly(string channelId, string category, string detail)
    {
        var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
        lock (metrics)
        {
            metrics.ContinuityAnomalyCount++;
            metrics.LastContinuityAnomalyAt = DateTime.UtcNow;
            metrics.LastContinuityCategory = category;
            metrics.LastContinuityDetail = detail.Length <= 240 ? detail : detail[..240];
            metrics.ContinuityDegraded = true;
        }
    }

    public static void MarkContinuityRecoveryStarted(string channelId)
    {
        var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
        lock (metrics)
        {
            metrics.ContinuityRecoveryInProgress = true;
            metrics.ContinuityRecoverySessionId = "";
            metrics.ContinuityRecoveryStartedAt = DateTime.UtcNow;
            metrics.ContinuityRecoveryPending = false;
            metrics.ContinuityPendingSessionId = "";
            metrics.ContinuityPendingUntil = null;
            metrics.ContinuityDegraded = true;
            metrics.ContinuityRecoveryCount++;
        }
    }

    public static void MarkContinuityRecoveryPending(
        string channelId,
        string sessionId,
        DateTime retryAtUtc)
    {
        var metrics = Metrics.GetOrAdd(channelId, _ => new ChannelMetrics());
        lock (metrics)
        {
            metrics.ContinuityRecoveryPending = true;
            metrics.ContinuityPendingSessionId = sessionId;
            metrics.ContinuityPendingUntil = retryAtUtc;
            metrics.ContinuityDegraded = true;
        }
    }

    public static void ClearContinuityRecoveryPending(string channelId, string? sessionId = null)
    {
        if (!Metrics.TryGetValue(channelId, out var metrics)) return;
        lock (metrics)
        {
            if (sessionId != null &&
                !string.Equals(metrics.ContinuityPendingSessionId, sessionId, StringComparison.Ordinal))
                return;
            metrics.ContinuityRecoveryPending = false;
            metrics.ContinuityPendingSessionId = "";
            metrics.ContinuityPendingUntil = null;
        }
    }

    public static void CancelContinuityRecovery(string channelId, bool clearDegraded)
    {
        if (!Metrics.TryGetValue(channelId, out var metrics)) return;
        lock (metrics)
        {
            metrics.ContinuityRecoveryInProgress = false;
            metrics.ContinuityRecoverySessionId = "";
            metrics.ContinuityRecoveryStartedAt = null;
            metrics.ContinuityRecoveryPending = false;
            metrics.ContinuityPendingSessionId = "";
            metrics.ContinuityPendingUntil = null;
            if (clearDegraded) metrics.ContinuityDegraded = false;
        }
    }

    public static void ExpireContinuityRecovery(string channelId, TimeSpan timeout)
    {
        if (!Metrics.TryGetValue(channelId, out var metrics)) return;
        lock (metrics)
        {
            if (!metrics.ContinuityRecoveryInProgress || !metrics.ContinuityRecoveryStartedAt.HasValue ||
                DateTime.UtcNow - metrics.ContinuityRecoveryStartedAt.Value <= timeout)
                return;
            metrics.ContinuityRecoveryInProgress = false;
            metrics.ContinuityRecoverySessionId = "";
            metrics.ContinuityRecoveryStartedAt = null;
            metrics.ContinuityDegraded = false;
        }
    }

    public static void BindContinuityRecoverySession(string channelId, string sessionId)
    {
        if (!Metrics.TryGetValue(channelId, out var metrics)) return;
        lock (metrics)
        {
            if (metrics.ContinuityRecoveryInProgress)
                metrics.ContinuityRecoverySessionId = sessionId;
        }
    }

    public static bool MarkContinuityRecovered(string channelId, string sessionId)
    {
        if (!Metrics.TryGetValue(channelId, out var metrics)) return false;
        lock (metrics)
        {
            if (!metrics.ContinuityRecoveryInProgress ||
                !string.Equals(metrics.ContinuityRecoverySessionId, sessionId, StringComparison.Ordinal))
                return false;

            metrics.ContinuityRecoveryInProgress = false;
            metrics.ContinuityRecoverySessionId = "";
            metrics.ContinuityRecoveryStartedAt = null;
            // 本轮恢复启动后，新会话可能已收到另一项强异常；不能把新排队任务的健康告警一起抹掉。
            metrics.ContinuityDegraded = metrics.ContinuityRecoveryPending;
            metrics.LastContinuityRecoveredAt = DateTime.UtcNow;
            return true;
        }
    }

    public static bool MarkContinuityStableSession(string channelId, DateTime sessionCreatedAtUtc)
    {
        if (!Metrics.TryGetValue(channelId, out var metrics)) return false;
        lock (metrics)
        {
            if (metrics.ContinuityRecoveryPending || metrics.ContinuityRecoveryInProgress ||
                !metrics.ContinuityDegraded || !metrics.LastContinuityAnomalyAt.HasValue ||
                sessionCreatedAtUtc <= metrics.LastContinuityAnomalyAt.Value)
                return false;

            metrics.ContinuityDegraded = false;
            metrics.LastContinuityRecoveredAt = DateTime.UtcNow;
            return true;
        }
    }

    public static ChannelState GetState(string channelId)
    {
        lock (StatusLock)
        {
            return ChannelStatuses.FirstOrDefault(c => c.Id == channelId)?.State ?? ChannelState.Checking;
        }
    }

    public static Task<PlatformCookieStatus> CheckPlatformCookieAsync(string platform) =>
        StartPlatformCookieCheck(platform, onWake: false, CookieVerifier.VerifyAsync)!;

    internal static Task<PlatformCookieStatus>? StartPlatformCookieCheck(string platform, bool onWake,
        Func<string, string?, Task<PlatformCookieStatus>> verify)
    {
        string p = (platform ?? "").Trim().ToLowerInvariant();
        lock (ConfigLock)
        {
            string cookie = Config.CookieProfiles.GetValueOrDefault(p) ?? "";
            if (onWake && (p is not ("huya" or "douyu" or "bilibili") ||
                string.IsNullOrWhiteSpace(cookie) || PlatformCookieStatuses.ContainsKey(p))) return null;
            var key = (p, cookie);
            if (PendingCookieChecks.TryGetValue(key, out var pending)) return pending;
            return PendingCookieChecks[key] = Task.Run(async () =>
            {
                try { return await VerifyPlatformCookieAsync(p, cookie, verify); }
                finally { lock (ConfigLock) PendingCookieChecks.Remove(key); }
            });
        }
    }

    private static async Task<PlatformCookieStatus> VerifyPlatformCookieAsync(string p, string cookie,
        Func<string, string?, Task<PlatformCookieStatus>> verify)
    {
        PlatformCookieStatuses.TryGetValue(p, out var previousStatus);
        PlatformCookieStatus newStatus;
        try { newStatus = await verify(p, cookie); }
        catch (Exception)
        {
            newStatus = new PlatformCookieStatus { Platform = p, Configured = !string.IsNullOrWhiteSpace(cookie),
                IsNetworkError = true, LastChecked = DateTime.Now, Message = "平台检测暂不可用" };
        }

        // 【关键防误判机制】：网络/SSL等非认证错误绝不能改变已授权凭据的有效状态
        if (newStatus.Configured && newStatus.IsNetworkError)
        {
            if (previousStatus != null && previousStatus.Configured && previousStatus.IsValid)
            {
                // 维持上一次已授权有效状态与用户名
                newStatus.IsValid = true;
                newStatus.Username = previousStatus.Username;
                newStatus.Message = string.IsNullOrWhiteSpace(previousStatus.Username)
                    ? "已授权有效 (网络波动，保持状态)"
                    : $"{previousStatus.Message} (网络检测波动)";
            }
            else
            {
                // 首次若遇网络异常，默认视作已配置有效状态，不误判为过期
                newStatus.IsValid = true;
                newStatus.Message = "已配置 (网络波动，待下次复判)";
            }
        }

        lock (ConfigLock)
            if (cookie == (Config.CookieProfiles.GetValueOrDefault(p) ?? "")) PlatformCookieStatuses[p] = newStatus;
        return newStatus;
    }

    public static async Task CheckAllPlatformCookiesAsync()
    {
        await CheckPlatformCookieAsync("huya");
        await CheckPlatformCookieAsync("douyu");
        await CheckPlatformCookieAsync("bilibili");
        await CheckPlatformCookieAsync("youtube");
    }
}

// -------------------------------------------------------------
// Background Services
// -------------------------------------------------------------

public class RenderService : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Console.IsOutputRedirected)
        {
            Console.WriteLine("[Console] 检测到重定向输出，已禁用每秒仪表盘重绘；请使用 Web 管理端和结构化生命周期日志。");
            try { await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken); }
            catch (OperationCanceledException) { }
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try 
            {
                int safeWidth = 100;
                int safeHeight = 20;
                try { 
                    safeWidth = Math.Max(1, Console.WindowWidth - 1); 
                    safeHeight = Math.Max(10, Console.WindowHeight - 1);
                } catch { }

                try 
                {
                    Console.SetCursorPosition(0, 0);
                    Console.ForegroundColor = ConsoleColor.White;

                    Console.WriteLine("此窗口必须保持打开。按 [回车键] 可随时停止服务器...".PadRight(safeWidth));
                    Console.WriteLine(Globals.HttpServerStatus.PadRight(safeWidth));
                    Console.WriteLine(new string('=', safeWidth));
                    Console.WriteLine("频道状态 (管理后台: http://localhost:9898)：".PadRight(safeWidth));
                    Console.WriteLine(new string('-', safeWidth));

                    string timeText = $"最后刷新时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}";
                    Console.WriteLine(timeText.PadRight(safeWidth));
                    Console.WriteLine(new string('-', safeWidth));

                    int lineIndex = 7;
                    lock (Globals.StatusLock)
                    {
                        foreach (var status in Globals.ChannelStatuses)
                        {
                            if (lineIndex >= safeHeight) break;
                            Console.SetCursorPosition(0, lineIndex++);
                            Console.ForegroundColor = status.Color;

                            string cleanMessage = status.Message.Replace("\r", "").Replace("\n", " | ");
                            string msg = $"[{status.Name}] {cleanMessage}";
                            if (status.RetryCount > 0) msg += $"  (重试 {status.RetryCount} 次)";

                            Console.Write(msg.PadRight(safeWidth));
                        }

                        for (; lineIndex < safeHeight; lineIndex++)
                        {
                            Console.SetCursorPosition(0, lineIndex);
                            Console.Write(new string(' ', safeWidth));
                        }
                    }

                    Console.ResetColor();
                } catch (IOException) { }
            }
            catch { }

            try
            {
                await Task.Delay(1000, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }
}

public partial class StreamManagerService : BackgroundService, IAsyncDisposable
{
    private const int HEALTH_CHECK_SECONDS = 10;
    private const int STALE_THRESHOLD_SECONDS = 30;
    private const int MEDIA_FAULT_WINDOW_SECONDS = 30;
    private static readonly string? FFMPEG_EXE_PATH = ResolveFfmpegPath();
    private static readonly Lazy<bool> HuyaSegmentRetrySupported = new(() => FfmpegInputOptions.SupportsHlsSegmentRetry(FFMPEG_EXE_PATH));
    public static bool IsFfmpegAvailable => !string.IsNullOrEmpty(FFMPEG_EXE_PATH) && File.Exists(FFMPEG_EXE_PATH);

    // 每个频道对应一个 StreamingSession（包含 Process + 日志资源，可靠释放）
    private readonly ConcurrentDictionary<string, StreamingSession> _sessions = new();
    private readonly object _sessionLifecycleLock = new();
    private readonly HashSet<Task> _pendingSessionDisposals = [];
    private bool _stopping;
    private Task? _shutdownTask;

    // 【OnDemand 防启动风暴】每个频道一把启动锁，保证并发首次请求只创建一个 FFmpeg
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _startupLocks = new();

    // 【OnDemand 主播在线探测记录】控制待机频道探测频率，避免频繁请求上游
    private readonly ChannelProbeSchedule _probeSchedule = new();

    // reader/HTTP 代理只投递故障信号；唯一的后台状态机线程负责判定和重启，避免 reader 自等待死锁。
    private readonly ConcurrentQueue<MediaFaultSignal> _mediaFaultSignals = new();
    private readonly ConcurrentDictionary<string, List<MediaFaultSignal>> _recentMediaFaults = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AutomaticRecoveryBudget> _automaticRecoveryBudgets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _automaticRetryNotBefore = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingMediaRecovery> _pendingMediaRecoveries = new(StringComparer.Ordinal);

    // 触发器：API 更新配置时立即唤醒巡检
    private readonly SemaphoreSlim _triggerSemaphore = new(0, 1);
    private DateTime _lastCookieCheckTime = DateTime.MinValue;

    private sealed record PendingMediaRecovery(
        MediaFaultSignal Signal, DateTime RetryAtUtc, HlsOutputProgress? OutputBaseline, DateTime LastSeenAtUtc);

    public StreamManagerService() : this(CreateHuyaProbeClient()) { }

    internal StreamManagerService(HttpClient huyaProbeClient,
        Func<ChannelConfig, CancellationToken, Task<YouTubeLiveSource>>? resolveYouTube = null,
        Func<string, string?, Task<PlatformCookieStatus>>? verifyCookie = null)
    {
        _huyaProbeClient = huyaProbeClient;
        _verifyCookie = verifyCookie ?? CookieVerifier.VerifyAsync;
        _resolveYouTube = resolveYouTube ?? ((channel, token) =>
            YouTubeExtractor.ResolveAsync(channel.Url, channel.Quality, channel.Cookies, token, channel.TitleFilter));
        Globals.StreamManager = this;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // 先封住新会话并清理进程，避免上游解析迟迟不返回时留下 FFmpeg。
        Task cleanup = StopAllSessionsAsync();
        try { await base.StopAsync(cancellationToken).ConfigureAwait(false); }
        finally { await cleanup.ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        // RunAsync 启动失败时也会释放 DI 宿主，但不一定调用 StopAsync。
        base.Dispose();
        await StopAllSessionsAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    public override void Dispose()
    {
        base.Dispose();
        StopAllSessionsAsync().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    internal static bool IsOfflineResult(string? error) =>
        error?.StartsWith("解析失败: Not Live", StringComparison.OrdinalIgnoreCase) == true;

    internal static (ChannelState State, string Message) ClosedSourceStatus(string? error)
    {
        if (error?.Contains("YouTube 直播已结束", StringComparison.Ordinal) == true)
            return (ChannelState.Ended, "直播已结束");
        return (ChannelState.Offline, error?.Contains("YouTube 直播已预约", StringComparison.Ordinal) == true ? "已预约" : "未开播");
    }

    internal string? GetYouTubeOutputQuality(string channelId)
    {
        if (FFMPEG_EXE_PATH == null || !_sessions.TryGetValue(channelId, out var session) || SessionHasExited(session))
            return null;
        if (_playback.TryGetValue(channelId, out var channel))
        {
            lock (channel)
                if (channel.Current.IsShowingSlate(DateTimeOffset.UtcNow)) return null;
        }
        return session.ReadOutputQuality(FFMPEG_EXE_PATH, Path.Combine(Globals.HLS_FULL_PATH, channelId));
    }

    internal static bool IsAuthenticationError(string? error) =>
        error?.StartsWith("解析失败: Cookie Invalid", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsYouTubeBotCheckError(string? error) =>
        error?.StartsWith("解析失败: YouTube Bot Check：", StringComparison.Ordinal) == true;

    internal void ReportSourceError(ChannelConfig channel, string? error, bool incrementRetry)
    {
        var (category, message) = error switch
        {
            _ when IsYouTubeBotCheckError(error) => ("youtube-bot-check", "需要人机验证"),
            _ when IsAuthenticationError(error) => ("authentication", "Cookie失效或需登录"),
            _ when incrementRetry => ("extractor", $"获取失败: {error}"),
            _ => ("extractor", string.IsNullOrWhiteSpace(error) ? "直播源解析失败" : error)
        };
        _probeSchedule.Record(channel, ChannelState.Error, DateTime.UtcNow, accessFailure: category != "extractor");
        Globals.RecordError(channel.Id);
        Globals.UpdateState(channel.Id, ChannelState.Error);
        Globals.UpdateStatus(channel.Id, message, ConsoleColor.Red, incrementRetry);

        if (string.Equals(channel.Platform, "youtube", StringComparison.OrdinalIgnoreCase))
            LogHuyaEvent(channel.Id, "source-unavailable", $"category={category}");
        else if (incrementRetry || category != "authentication")
            LogLifecycle(channel.Id, "source-unavailable", $"category={category} reason={error}");
    }

    internal async Task ReloadYouTubeChannelsAsync(bool reopen = true)
    {
        string[] ids;
        lock (Globals.ConfigLock)
            ids = Globals.Config.Channels.Where(c => c.Platform == "youtube").Select(c => c.Id).ToArray();
        foreach (string id in ids) await ApplyEditedSourceAsync(id, reopen);
    }

    private void ResetProbeBackoff(string id)
    {
        _probeSchedule.Reset(id);
        lock (Globals.StatusLock)
        {
            var status = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == id);
            if (status != null) status.RetryCount = 0;
        }
    }

    internal async Task ApplyEditedSourceAsync(string id, bool reopen = true)
    {
        var gate = _startupLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            ResetProbeBackoff(id);
            ResetYouTubeSource(id);
            _sleepVerdicts.TryRemove(id, out _);
            _automaticRetryNotBefore.TryRemove(id, out _);
            if (!reopen) return;
            if (_sessions.ContainsKey(id)) await StopSessionAsync(id);
            Globals.Extractors.TryRemove(id, out _);
            if (GetEnabledChannel(id) != null) Globals.UpdateState(id, ChannelState.Checking);
        }
        finally { gate.Release(); }
    }

    private static string SafeLogValue(string? value)
    {
        string safe = (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return safe.Length <= 180 ? safe : safe[..180];
    }

    private static void LogLifecycle(string channelId, string eventName, string details) =>
        Console.WriteLine($"{DateTime.UtcNow:O} [StreamLifecycle] channel={SafeLogValue(channelId)} event={SafeLogValue(eventName)} {SafeLogValue(details)}");

    public void NotifyConfigChanged()
    {
        try { _triggerSemaphore.Release(); } catch { }
    }

    /// <summary>Huya 代理提交经过串行比较后的连续性信号；不在请求线程内执行重启。</summary>
    public void ReportHuyaContinuitySignal(string channelId, HlsContinuityAssessment assessment)
    {
        if (!_sessions.TryGetValue(channelId, out var session)) return;
        int processId;
        try
        {
            if (session.Process.HasExited) return;
            processId = session.Process.Id;
        }
        catch { return; }

        EnqueueMediaFault(new MediaFaultSignal(
            channelId,
            session.SessionId,
            processId,
            DateTime.UtcNow,
            MediaFaultKind.HuyaContinuity,
            assessment.Category,
            assessment.Detail,
            assessment.RequiresImmediateRecovery,
            Math.Max(1, assessment.SkippedSegments)));
    }

    private void EnqueueMediaFault(MediaFaultSignal signal)
    {
        _mediaFaultSignals.Enqueue(signal);
        NotifyConfigChanged();
    }

    /// <summary>频道是否有仍在运行的 FFmpeg 会话。</summary>
    public bool IsChannelSessionRunning(string channelId)
    {
        try
        {
            return _sessions.TryGetValue(channelId, out var session) && !session.Process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>手动重启频道（API 调用）</summary>
    public async Task RestartChannelAsync(string channelId)
    {
        var startLock = _startupLocks.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
        await startLock.WaitAsync();
        try
        {
            ChannelConfig? channel;
            lock (Globals.ConfigLock)
                channel = Globals.Config.Channels.FirstOrDefault(c => c.Id == channelId && c.Enable);

            var status = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == channelId);
            if (channel == null || status == null)
                return;

            if (string.Equals(channel.Platform, "youtube", StringComparison.OrdinalIgnoreCase))
            {
                ResetProbeBackoff(channelId);
                ResetYouTubeSource(channelId);
            }
            _sleepVerdicts.TryRemove(channelId, out _);
            if (IsAutoSleepChannel(channel)) RecordDemand(channelId, prewarm: true);
            _pendingMediaRecoveries.TryRemove(channelId, out _);
            _recentMediaFaults.TryRemove(channelId, out _);
            _automaticRetryNotBefore.TryRemove(channelId, out _);
            Globals.CancelContinuityRecovery(channelId, clearDegraded: true);
            Globals.RecordRestart(channelId, "manual");
            LogLifecycle(channelId, "restart", "reason=manual");
            Globals.UpdateState(channelId, ChannelState.Restarting);
            Globals.UpdateStatus(channelId, "手动重启中...", ConsoleColor.Yellow);
            await StopSessionAsync(channelId);
            await ResetSourceStateAsync(channel, CancellationToken.None);
            await StartSingleChannelCoreAsync(channel, status, CancellationToken.None);
        }
        finally
        {
            startLock.Release();
            NotifyConfigChanged();
        }
    }

    /// <summary>停止并释放单个频道的 FFmpeg 会话（线程安全，正确释放所有资源）</summary>
    public async Task StopSessionAsync(string channelId)
    {
        CancelHuyaProbe(channelId);
        Task? disposal = null;
        lock (_sessionLifecycleLock)
        {
            if (_sessions.TryRemove(channelId, out var session))
            {
                disposal = session.DisposeAsync().AsTask();
                _pendingSessionDisposals.Add(disposal);
            }
        }
        if (disposal != null)
        {
            try { await disposal.ConfigureAwait(false); }
            finally
            {
                lock (_sessionLifecycleLock) _pendingSessionDisposals.Remove(disposal);
            }
        }

        // 会话停止后立即撤下旧清单；否则 OnDemand 的下一位客户端会播放停流前的时间轴。
        RemovePublishedPlaylist(channelId);
        CleanupOldHlsArtifacts(Path.Combine(Globals.HLS_FULL_PATH, channelId));
    }

    /// <summary>删除频道时调用：停止会话并清理目录和缓存</summary>
    public async Task StopAndCleanChannelAsync(string channelId)
    {
        await CancelDemandStartAsync(channelId);
        ResetYouTubeSource(channelId);
        _sleepVerdicts.TryRemove(channelId, out _);
        _unconfirmedDemand.TryRemove(channelId, out _);
        _playback.TryRemove(channelId, out _);
        await StopSessionAsync(channelId);
        Globals.CancelContinuityRecovery(channelId, clearDegraded: true);
        string dir = Path.Combine(Globals.HLS_FULL_PATH, channelId);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        Globals.Extractors.TryRemove(channelId, out _);
        Globals.M3u8Cache.TryRemove(channelId, out _);
        Globals.LastClientAccessTime.TryRemove(channelId, out _);
        _probeSchedule.Reset(channelId);
        _startupLocks.TryRemove(channelId, out _);
        _recentMediaFaults.TryRemove(channelId, out _);
        _automaticRecoveryBudgets.TryRemove(channelId, out _);
        _automaticRetryNotBefore.TryRemove(channelId, out _);
        _pendingMediaRecoveries.TryRemove(channelId, out _);
        _huyaLineStates.TryRemove(channelId, out _);
        CancelHuyaProbe(channelId);
    }

    private static void RemovePublishedPlaylist(string channelId)
    {
        string channelDir = Path.Combine(Globals.HLS_FULL_PATH, channelId);
        try
        {
            if (!Directory.Exists(channelDir)) return;
            foreach (string file in Directory.GetFiles(channelDir, "stream.m3u8*", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private void CleanupOldHlsArtifacts(string channelDir)
    {
        try
        {
            if (!Directory.Exists(channelDir)) return;

            var referencedSegments = GetRetainedPlaybackFiles(Path.GetFileName(channelDir));
            string playlistPath = Path.Combine(channelDir, "stream.m3u8");
            if (File.Exists(playlistPath))
            {
                try
                {
                    using var fs = new FileStream(playlistPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs, Encoding.UTF8);
                    while (reader.ReadLine() is { } rawLine)
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line.StartsWith('#')) continue;
                        string pathOnly = line.Split('?', 2)[0];
                        string fileName = Path.GetFileName(pathOnly.Replace('/', Path.DirectorySeparatorChar));
                        if (fileName.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
                            referencedSegments.Add(fileName);
                    }
                }
                catch { }
            }

            DateTime cutoff = DateTime.UtcNow.AddSeconds(-Globals.HLS_SEGMENT_RETENTION_SECONDS);
            foreach (string file in Directory.GetFiles(channelDir, "*.ts", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (!referencedSegments.Contains(Path.GetFileName(file)) && File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch { }
            }

            foreach (string file in Directory.GetFiles(channelDir, "*.tmp", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }

    private async Task ProcessMediaFaultSignalsAsync(
        IReadOnlyList<ChannelConfig> currentChannels,
        CancellationToken stoppingToken)
    {
        var recoveryDecisions = new Dictionary<string, MediaFaultSignal>(StringComparer.Ordinal);
        DateTime cutoff = DateTime.UtcNow.AddSeconds(-MEDIA_FAULT_WINDOW_SECONDS);

        while (_mediaFaultSignals.TryDequeue(out var signal))
        {
            if (!_sessions.TryGetValue(signal.ChannelId, out var currentSession) ||
                !string.Equals(currentSession.SessionId, signal.SessionId, StringComparison.Ordinal))
                continue;

            try
            {
                if (currentSession.Process.HasExited || currentSession.Process.Id != signal.ProcessId)
                    continue;
            }
            catch { continue; }

            if (signal.Kind == MediaFaultKind.TransportFailure)
            {
                RecordHuyaTransportFailure(signal);
                continue;
            }

            if (signal.Kind == MediaFaultKind.SegmentSkip && signal.ExpiredFromPlaylist &&
                _huyaLineStates.TryGetValue(signal.ChannelId, out var lineState))
            {
                lock (lineState)
                    lineState.RecordExpiredSegmentSkip(signal.SessionId, signal.RouteGeneration,
                        signal.OccurredAtUtc, DateTime.UtcNow);
            }

            Globals.RecordContinuitySignal(signal.ChannelId, signal.Category);

            if (!_recentMediaFaults.TryGetValue(signal.ChannelId, out var recent) ||
                recent.Any(existing => !string.Equals(existing.SessionId, signal.SessionId, StringComparison.Ordinal)))
            {
                recent = [];
                _recentMediaFaults[signal.ChannelId] = recent;
            }

            recent.RemoveAll(item => item.OccurredAtUtc < cutoff);
            recent.Add(signal);
            if (recent.Count > 256) recent.RemoveRange(0, recent.Count - 256);

            var strongEvidence = MediaRecoveryPolicy.SelectStrongEvidence(recent, currentSession.CreatedAtUtc, DateTime.UtcNow);
            if (strongEvidence == null)
            {
                // 保留最早的观察基线；后续轻微告警不能反复推迟截止时间，更不能覆盖排队的强异常。
                if (!_pendingMediaRecoveries.TryGetValue(signal.ChannelId, out var existing) ||
                    !string.Equals(existing.Signal.SessionId, signal.SessionId, StringComparison.Ordinal))
                {
                    var observedSignal = signal with { RequiresImmediateRecovery = false };
                    _pendingMediaRecoveries[signal.ChannelId] = new PendingMediaRecovery(
                        observedSignal,
                        DateTime.UtcNow.AddSeconds(MediaRecoveryPolicy.ObservationSeconds),
                        ReadOutputProgress(signal.ChannelId), signal.OccurredAtUtc);
                    LogHuyaEvent(signal.ChannelId, "media-continuity-observed",
                        $"category={signal.Category} sessionId={ShortSessionId(signal.SessionId)} pid={signal.ProcessId} " +
                        $"action=check-output-progress detail={SafeLogValue(signal.Detail)}");
                }
                else
                {
                    _pendingMediaRecoveries[signal.ChannelId] = existing with
                    { LastSeenAtUtc = signal.OccurredAtUtc };
                }
                continue;
            }

            if (recoveryDecisions.ContainsKey(signal.ChannelId)) continue;

            string detail = SafeLogValue(strongEvidence.Detail);
            Globals.RecordContinuityAnomaly(signal.ChannelId, strongEvidence.Category, detail);
            recoveryDecisions[signal.ChannelId] = strongEvidence;
            LogHuyaEvent(
                signal.ChannelId,
                "media-continuity-anomaly",
                $"category={strongEvidence.Category} sessionId={ShortSessionId(signal.SessionId)} pid={signal.ProcessId} detail={detail}");
        }

        // 冷却到期也必须重核证据的新鲜度，不能把数分钟前的强告警当作当前损坏。
        foreach (var pending in _pendingMediaRecoveries.ToArray())
        {
            MediaFaultSignal signal = pending.Value.Signal;
            if (!_sessions.TryGetValue(signal.ChannelId, out var session) ||
                !string.Equals(session.SessionId, signal.SessionId, StringComparison.Ordinal))
            {
                _pendingMediaRecoveries.TryRemove(pending.Key, out _);
                Globals.ClearContinuityRecoveryPending(signal.ChannelId, signal.SessionId);
                continue;
            }
            try
            {
                if (session.Process.HasExited || session.Process.Id != signal.ProcessId)
                {
                    _pendingMediaRecoveries.TryRemove(pending.Key, out _);
                    Globals.ClearContinuityRecoveryPending(signal.ChannelId, signal.SessionId);
                    continue;
                }
            }
            catch
            {
                _pendingMediaRecoveries.TryRemove(pending.Key, out _);
                Globals.ClearContinuityRecoveryPending(signal.ChannelId, signal.SessionId);
                continue;
            }
            if (recoveryDecisions.ContainsKey(signal.ChannelId)) continue;
            _recentMediaFaults.TryGetValue(signal.ChannelId, out var recent);
            var evaluation = MediaRecoveryPolicy.EvaluatePendingRecovery(signal, pending.Value.LastSeenAtUtc,
                recent ?? [], pending.Value.OutputBaseline, ReadOutputProgress(signal.ChannelId),
                session.CreatedAtUtc, DateTime.UtcNow);
            if (evaluation.Disposition == MediaRecoveryDisposition.CancelObservation)
            {
                _pendingMediaRecoveries.TryRemove(pending.Key, out _);
                Globals.CancelContinuityRecovery(signal.ChannelId, clearDegraded: true);
                LogHuyaEvent(signal.ChannelId, "media-continuity-observation-cleared",
                    $"category={signal.Category} sessionId={ShortSessionId(signal.SessionId)} pid={signal.ProcessId} " +
                    $"reason={evaluation.Reason}");
                continue;
            }
            if (evaluation.Disposition != MediaRecoveryDisposition.Recover) continue;
            if (pending.Value.RetryAtUtc > DateTime.UtcNow) continue;
            if (!signal.RequiresImmediateRecovery)
            {
                Globals.RecordContinuityAnomaly(signal.ChannelId, signal.Category, signal.Detail);
                LogHuyaEvent(signal.ChannelId, "media-continuity-anomaly",
                    $"category={signal.Category} sessionId={ShortSessionId(signal.SessionId)} pid={signal.ProcessId} " +
                    "reason=output-not-recovered");
            }
            recoveryDecisions.TryAdd(signal.ChannelId, evaluation.Evidence ?? signal);
        }

        foreach (var decision in recoveryDecisions.Values)
        {
            if (stoppingToken.IsCancellationRequested) break;
            ChannelConfig? channel = currentChannels.FirstOrDefault(item =>
                item.Enable && string.Equals(item.Id, decision.ChannelId, StringComparison.Ordinal));
            if (channel == null) continue;
            await TryAutomaticContinuityRecoveryAsync(channel, decision, stoppingToken);
        }
    }

    private async Task TryAutomaticContinuityRecoveryAsync(
        ChannelConfig channel,
        MediaFaultSignal signal,
        CancellationToken stoppingToken)
    {
        if (!_sessions.TryGetValue(channel.Id, out var session) || session.SessionId != signal.SessionId) return;
        await TryRecoverChannelAsync(channel, session, "media-continuity", stoppingToken, signal);
    }

    private static HlsOutputProgress? ReadOutputProgress(string channelId) =>
        HlsOutputProgress.Read(Path.Combine(Globals.HLS_FULL_PATH, channelId, "stream.m3u8"));

    private static async Task ResetSourceStateAsync(ChannelConfig channel, CancellationToken cancellationToken)
    {
        if (!string.Equals(channel.Platform, "huya", StringComparison.OrdinalIgnoreCase))
        {
            Globals.Extractors.TryRemove(channel.Id, out _);
            Globals.M3u8Cache.TryRemove(channel.Id, out _);
            return;
        }

        var refreshLock = Globals.HuyaRefreshLocks.GetOrAdd(channel.Id, _ => new SemaphoreSlim(1, 1));
        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            Globals.Extractors.TryRemove(channel.Id, out _);
            Globals.M3u8Cache.TryRemove(channel.Id, out _);
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private static string ShortSessionId(string sessionId) =>
        sessionId.Length <= 12 ? sessionId : sessionId[..12];

    private static string? ResolveFfmpegPath()
    {
        string exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string localPath = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(localPath)) return localPath;

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string fullPath = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(fullPath)) return fullPath;
            }
            catch { }
        }
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunStreamManagerAsync(stoppingToken);
        }
        finally
        {
            // 预热或巡检中取消/异常也必须释放 FFmpeg，不能只依赖循环正常结束。
            await StopAllSessionsAsync();
        }
    }

    private async Task RunStreamManagerAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(FFMPEG_EXE_PATH) || !File.Exists(FFMPEG_EXE_PATH))
        {
            string err = "错误：未找到 FFmpeg！请将 ffmpeg.exe 放入程序同目录，或安装 FFmpeg 并加入系统 PATH 环境变量。";
            if (Globals.ChannelStatuses.Count > 0)
                Globals.UpdateStatus(Globals.ChannelStatuses.First().Id, err, ConsoleColor.Red);
            Console.WriteLine($"\n[FFmpeg缺失] {err}\n");
            return;
        }

        lock (Globals.ConfigLock)
        {
            foreach (var ch in Globals.Config.Channels.Where(c => c.Enable && IsAutoSleepChannel(c)))
            {
                if (Globals.Config.PrewarmEnabledChannels.Contains(ch.Id))
                    RecordDemand(ch.Id, prewarm: true);
                else if (File.Exists(TimelineCheckpointPath(ch.Id)))
                {
                    lock (_demandLock)
                        if (!HasDemand(ch.Id, Globals.Config.IdleTimeoutSeconds)) ResetSleepingPlayback(ch.Id);
                }
            }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            // 定期后台巡检 Cookie（每 30 分钟，启动时立即触发）
            if ((DateTime.UtcNow - _lastCookieCheckTime).TotalMinutes >= 30)
            {
                _lastCookieCheckTime = DateTime.UtcNow;
                _ = Task.Run(async () =>
                {
                    try { await CheckActivePlatformCookiesAsync(); }
                    catch (Exception) { Console.WriteLine("[Cookie巡检异常] 平台状态暂不可用"); }
                }, stoppingToken);
            }

            List<ChannelConfig> currentChannels;
            lock (Globals.ConfigLock)
            {
                currentChannels = Globals.Config.Channels.Select(SnapshotChannel).ToList();
            }

            var currentChannelIds = currentChannels.Select(c => c.Id).ToHashSet();

            // ---- 清理已被删除频道的会话 ----
            foreach (var runningId in _sessions.Keys.ToArray())
            {
                if (!currentChannelIds.Contains(runningId))
                    await StopAndCleanChannelAsync(runningId);
            }

            // ---- 同步 ChannelStatuses 列表 ----
            lock (Globals.StatusLock)
            {
                Globals.ChannelStatuses.RemoveAll(s => !currentChannelIds.Contains(s.Id));
                foreach (var ch in currentChannels)
                {
                    if (!Globals.ChannelStatuses.Any(s => s.Id == ch.Id))
                        Globals.ChannelStatuses.Add(new ChannelStatus { Id = ch.Id, Name = ch.Name });
                }
            }

            // 所有 reader / Huya HTTP 请求只会把事件投入队列；在此统一校验 sessionId/PID、
            // 保存证据并复用频道启动锁执行自愈。
            await ProcessMediaFaultSignalsAsync(currentChannels, stoppingToken);
            await ProcessHuyaProbesAsync(currentChannels, stoppingToken);

            int idleTimeoutSeconds;
            lock (Globals.ConfigLock) { idleTimeoutSeconds = Globals.Config.IdleTimeoutSeconds; }

            // ---- 遍历每个频道执行状态机逻辑 ----
            foreach (var channel in currentChannels)
            {
                if (stoppingToken.IsCancellationRequested) break;

                var status = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == channel.Id);
                if (status == null) continue;

                Globals.ExpireContinuityRecovery(
                    channel.Id,
                    TimeSpan.FromSeconds(Globals.MEDIA_CONTINUITY_DEGRADED_SECONDS));

                bool hasSession = _sessions.TryGetValue(channel.Id, out var session);
                if (hasSession) ReleaseIdleCompatibility(channel.Id, session!);

                // -- 频道已禁用 --
                if (!channel.Enable)
                {
                    ForgetDemand(channel.Id);
                    _playback.TryRemove(channel.Id, out _);
                    Globals.CancelContinuityRecovery(channel.Id, clearDegraded: true);
                    if (hasSession)
                    {
                        Globals.UpdateStatus(channel.Id, "已禁用，正在停止...", ConsoleColor.DarkGray);
                        await StopSessionAsync(channel.Id);
                    }
                    else
                    {
                        Globals.UpdateStatus(channel.Id, "已禁用", ConsoleColor.DarkGray);
                        Globals.UpdateState(channel.Id, ChannelState.Disabled);
                    }
                    continue;
                }

                if (await HandleDemandAsync(channel, status.State, hasSession, idleTimeoutSeconds, stoppingToken)) continue;
                CleanupOldHlsArtifacts(Path.Combine(Globals.HLS_FULL_PATH, channel.Id));

                // 常驻频道和仍有人观看重试画面的按需频道都由后台恢复。
                if (!hasSession)
                {
                    var currentState = Globals.GetState(channel.Id);
                    var metrics = Globals.Metrics.GetOrAdd(channel.Id, _ => new ChannelMetrics());
                    // 自愈保护：若因异常卡在 Starting/Restarting 超过 30 秒，强制解除并尝试重新拉起
                    bool isStuckStarting = (currentState == ChannelState.Starting || currentState == ChannelState.Restarting) &&
                                           metrics.LastStateChange.HasValue &&
                                           (DateTime.UtcNow - metrics.LastStateChange.Value).TotalSeconds > 30;

                    bool probeThrottled = ShouldDelaySourceRetry(channel.Id, currentState);

                    if (isStuckStarting)
                    {
                        LogLifecycle(channel.Id, "startup-state-recheck", $"state={currentState}");
                    }

                    if (!probeThrottled &&
                        (currentState != ChannelState.Starting && currentState != ChannelState.Restarting || isStuckStarting))
                    {
                        await StartSingleChannelAsync(channel, status, stoppingToken);
                    }
                    continue;
                }

                // -- 检查现有会话健康状态 --
                if (hasSession && session != null)
                {
                    if (!SessionHasExited(session) &&
                        TryScheduleHuyaProbe(channel, session))
                        continue;
                    if (SessionHasExited(session))
                    {
                        await RecoverExitedChannelAsync(channel, session, stoppingToken);
                    }
                    else if (session.YouTubeSourceExpired)
                    {
                        await TryRecoverChannelAsync(channel, session, "youtube-source-expired", stoppingToken);
                    }
                    else
                    {
                        string m3u8Path = Path.Combine(Globals.HLS_FULL_PATH, channel.Id, "stream.m3u8");
                        bool m3u8Exists = File.Exists(m3u8Path) && new FileInfo(m3u8Path).Length > 0;

                        if (m3u8Exists)
                        {
                            var lastWrite = File.GetLastWriteTimeUtc(m3u8Path);
                            if ((DateTime.UtcNow - lastWrite).TotalSeconds > STALE_THRESHOLD_SECONDS)
                            {
                                await TryRecoverChannelAsync(channel, session, "manifest-stale", stoppingToken);
                            }
                            else
                            {
                                if (session.IsYouTube)
                                {
                                    session.PublishedYouTubeMedia = true;
                                    if (MeasureYouTubeThroughput(channel, session) &&
                                        await TryRecoverChannelAsync(channel, session, "low-throughput", stoppingToken))
                                        continue;
                                }
                                Globals.UpdateStatus(channel.Id, "推流中", ConsoleColor.Green);
                                Globals.UpdateState(channel.Id, ChannelState.Streaming);
                                _probeSchedule.ClearFailures(channel.Id);
                                if (Globals.MarkContinuityRecovered(channel.Id, session.SessionId))
                                {
                                    LogLifecycle(
                                        channel.Id,
                                        "media-continuity-recovered",
                                        $"sessionId={ShortSessionId(session.SessionId)} pid={session.ProcessId}");
                                }
                                else
                                {
                                    Globals.MarkContinuityStableSession(channel.Id, session.CreatedAtUtc);
                                }
                                status.RetryCount = 0;
                            }
                        }
                        else
                        {
                            // stream.m3u8 尚未生成或为空：检查是否启动超时
                            int startupTimeout = Globals.Config.StartupTimeoutSeconds > 0 ? Globals.Config.StartupTimeoutSeconds : 30;
                            if ((DateTime.UtcNow - session.CreatedAtUtc).TotalSeconds > startupTimeout)
                            {
                                // 与时间线故障、切线和退出共用预算；重建时重新解析并保留上下播分类。
                                await TryRecoverChannelAsync(channel, session, "startup-timeout", stoppingToken);
                            }
                        }
                    }
                }
            }

            // 等待下一个巡检周期，或由 API 立即唤醒
            try
            {
                await _triggerSemaphore.WaitAsync(TimeSpan.FromSeconds(HEALTH_CHECK_SECONDS), stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }

    }

    internal async Task<string?> OpenPlaybackAsync(string channelId, bool onDemand, CancellationToken token,
        int wakeGraceMilliseconds = 1800)
    {
        if (onDemand) return await OpenDemandPlaybackAsync(channelId, token, wakeGraceMilliseconds);
        Globals.LastClientAccessTime[channelId] = DateTime.UtcNow;
        string? Read(ChannelState state) => state == ChannelState.Ended ? ReadEndedPlayback(channelId) : ReadPlaybackManifest(channelId,
            confirmedOffline: state == ChannelState.Offline, sourceError: state == ChannelState.Error);

        var state = Globals.GetState(channelId);
        var manifest = Read(state);
        if (manifest != null || state is not (ChannelState.Checking or ChannelState.Disabled or ChannelState.Starting))
            return manifest;

        // The first lookup can legitimately establish an offline waiting stream without starting FFmpeg.
        await EnsureChannelStreamingAsync(channelId, token);
        return token.IsCancellationRequested ? null : Read(Globals.GetState(channelId));
    }

    private bool HasRecentProbe(string channelId) => _probeSchedule.IsWaiting(channelId, DateTime.UtcNow);

    private bool ShouldDelaySourceRetry(string channelId, ChannelState state) =>
        state is ChannelState.Offline or ChannelState.Ended or ChannelState.Error && HasRecentProbe(channelId);

    private static ChannelConfig? GetEnabledChannel(string channelId)
    {
        lock (Globals.ConfigLock)
            return Globals.Config.Channels.FirstOrDefault(c => c.Enable && c.Id == channelId);
    }

    private static bool CanPublishSourceLookup(ChannelStatus status, ChannelConfig? owner, string fingerprint)
    {
        bool stillConfigured;
        lock (Globals.ConfigLock)
            stillConfigured = owner is { Enable: true } && Globals.Config.Channels.Contains(owner) &&
                SourceFingerprint(owner) == fingerprint;
        lock (Globals.StatusLock)
        {
            if (!Globals.ChannelStatuses.Contains(status)) return false; // Deleted and recreated with the same ID.
            if (stillConfigured) return true;
            if (status.State == ChannelState.Starting)
            {
                status.State = ChannelState.Checking;
                status.Message = "检测中...";
            }
            return false;
        }
    }

    /// <summary>
    /// OnDemand 核心：客户端首次访问触发 FFmpeg 按需启动。
    /// 使用 per-channel 锁防止并发请求产生多个 FFmpeg（启动风暴）。
    /// </summary>
    public async Task<bool> EnsureChannelStreamingAsync(string channelId, CancellationToken requestCancelled)
    {
        string m3u8Path = Path.Combine(Globals.HLS_FULL_PATH, channelId, "stream.m3u8");

        // 快速路径必须同时满足进程存活和清单新鲜；字典中残留的退出进程不能算成功。
        if (IsChannelSessionRunning(channelId) &&
            IsManifestFresh(m3u8Path))
        {
            MarkChannelStreaming(channelId);
            return true;
        }

        // 获取或创建本频道的启动锁
        var startLock = _startupLocks.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));

        int configuredStartupTimeout;
        lock (Globals.ConfigLock)
            configuredStartupTimeout = Globals.Config.StartupTimeoutSeconds;
        int startupTimeout = configuredStartupTimeout > 0 ? configuredStartupTimeout : 30;

        // 等待同频道正在进行的启动完成。
        bool lockAcquired;
        try { lockAcquired = await startLock.WaitAsync(TimeSpan.FromSeconds(startupTimeout + 5), requestCancelled); }
        catch (OperationCanceledException) { return false; }

        if (!lockAcquired) return false;

        try
        {
            var channel = GetEnabledChannel(channelId);
            if (channel == null) return false;

            ChannelStatus? status;
            lock (Globals.StatusLock)
            {
                // The M3U reflects a newly enabled channel before the next background status sync.
                status = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == channelId);
                if (status == null)
                {
                    status = new ChannelStatus { Id = channel.Id, Name = channel.Name };
                    Globals.ChannelStatuses.Add(status);
                }
            }

            if (!_sessions.ContainsKey(channelId) && ShouldDelaySourceRetry(channelId, status.State))
                return false;

            if (_sessions.TryGetValue(channelId, out var existingSession))
            {
                bool processRunning;
                try { processRunning = !existingSession.Process.HasExited; }
                catch { processRunning = false; }

                if (processRunning)
                {
                    if (IsManifestFresh(m3u8Path))
                    {
                        MarkChannelStreaming(channelId);
                        return true;
                    }

                    double remainingStartupSeconds = startupTimeout -
                        (DateTime.UtcNow - existingSession.CreatedAtUtc).TotalSeconds;
                    if (remainingStartupSeconds > 0 &&
                        await WaitForFreshManifestAsync(channelId, m3u8Path, remainingStartupSeconds, requestCancelled))
                    {
                        MarkChannelStreaming(channelId);
                        return true;
                    }

                    if (requestCancelled.IsCancellationRequested) return false;
                }

                // 已绑定的虎牙会话由巡检统一处置。播放器重试不能取消正在进行的退出或停滞探测。
                if (existingSession.RouteGeneration > 0 &&
                    string.Equals(channel.Platform, "huya", StringComparison.OrdinalIgnoreCase))
                {
                    NotifyConfigChanged();
                    return false;
                }

                // 退出进程或长时间不再更新清单：先完整释放，再启动新时间轴。
                await StopSessionAsync(channelId);
            }

            Globals.UpdateState(channelId, ChannelState.Starting);
            Globals.UpdateStatus(channelId, "客户端请求触发启动...", ConsoleColor.Cyan);

            await StartSingleChannelCoreAsync(channel, status, requestCancelled);

            if (!IsChannelSessionRunning(channelId)) return false;

            bool manifestReady = await WaitForFreshManifestAsync(channelId, m3u8Path, startupTimeout, requestCancelled);
            if (manifestReady) MarkChannelStreaming(channelId);
            return manifestReady;
        }
        catch (OperationCanceledException) { return false; }
        finally
        {
            startLock.Release();
        }
    }

    private async Task StopIdlePlaybackAsync(string channelId, int idleTimeoutSeconds, CancellationToken token)
    {
        lock (_demandLock)
        {
            if (!HasDemand(channelId, idleTimeoutSeconds) && _demandStarts.TryGetValue(channelId, out var job))
                job.Cancellation.Cancel();
        }
        var gate = _startupLocks.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
        if (token.IsCancellationRequested || !gate.Wait(0)) return;
        try
        {
            var channel = GetEnabledChannel(channelId);
            if (channel == null || !IsAutoSleepChannel(channel) || HasDemand(channelId, idleTimeoutSeconds)) return;
            await StopSessionAsync(channelId);
            lock (_demandLock)
            {
                if (HasDemand(channelId, idleTimeoutSeconds)) { NotifyConfigChanged(); return; }
                ForgetDemand(channelId);
                lock (Globals.StatusLock)
                {
                    var status = Globals.ChannelStatuses.Find(s => s.Id == channelId);
                    if (status == null) return;
                    if (ShouldDelaySourceRetry(channelId, status.State))
                        _sleepVerdicts[channelId] = (status.State, status.Message, status.Color);
                    Globals.UpdateState(channelId, ChannelState.Sleeping);
                    Globals.UpdateStatus(channelId, "休眠中", ConsoleColor.DarkGray);
                }
                ResetSleepingPlayback(channelId);
            }
            _pendingMediaRecoveries.TryRemove(channelId, out _);
            _recentMediaFaults.TryRemove(channelId, out _);
            _automaticRetryNotBefore.TryRemove(channelId, out _);
            _automaticRecoveryBudgets.TryRemove(channelId, out _);
            ResetYouTubeSource(channelId);
            Globals.CancelContinuityRecovery(channelId, clearDegraded: true);
        }
        finally { gate.Release(); }
    }

    private static bool HasRecentClient(string channelId, int idleTimeoutSeconds) =>
        Globals.LastClientAccessTime.TryGetValue(channelId, out var lastAccess) &&
        (DateTime.UtcNow - lastAccess).TotalSeconds < idleTimeoutSeconds;

    private void MarkChannelStreaming(string channelId)
    {
        _probeSchedule.ClearFailures(channelId);
        if (Globals.GetState(channelId) != ChannelState.Streaming)
            Globals.UpdateState(channelId, ChannelState.Streaming);
        Globals.UpdateStatus(channelId, "推流中", ConsoleColor.Green);
        lock (Globals.StatusLock)
        {
            var status = Globals.ChannelStatuses.FirstOrDefault(s => s.Id == channelId);
            if (status != null) status.RetryCount = 0;
        }
    }

    private async Task<bool> WaitForFreshManifestAsync(
        string channelId,
        string m3u8Path,
        double timeoutSeconds,
        CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(Math.Max(0.5, timeoutSeconds));
        while (DateTime.UtcNow < deadline)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            if (!IsChannelSessionRunning(channelId)) return false;
            if (IsManifestFresh(m3u8Path)) return true;
            await Task.Delay(250, cancellationToken);
        }

        return IsChannelSessionRunning(channelId) && IsManifestFresh(m3u8Path);
    }

    private static bool IsManifestFresh(string m3u8Path)
    {
        try
        {
            var file = new FileInfo(m3u8Path);
            return file.Exists && file.Length > 0 &&
                DateTime.UtcNow - file.LastWriteTimeUtc <= TimeSpan.FromSeconds(Globals.HLS_MANIFEST_FRESH_SECONDS);
        }
        catch
        {
            return false;
        }
    }

    private async Task StartSingleChannelAsync(ChannelConfig channel, ChannelStatus status, CancellationToken ct)
    {
        var startLock = _startupLocks.GetOrAdd(channel.Id, _ => new SemaphoreSlim(1, 1));
        try
        {
            await startLock.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (IsChannelSessionRunning(channel.Id)) return;
            var configured = GetEnabledChannel(channel.Id);
            if (configured == null) return;
            if (IsAutoSleepChannel(configured))
            {
                if (!HasDemand(channel.Id, Globals.Config.IdleTimeoutSeconds) || ct.IsCancellationRequested) return;
                if (status.State == ChannelState.Sleeping &&
                    _sleepVerdicts.TryRemove(channel.Id, out var prior) && ShouldDelaySourceRetry(channel.Id, prior.State))
                {
                    Globals.UpdateState(channel.Id, prior.State);
                    Globals.UpdateStatus(channel.Id, prior.Message, prior.Color);
                }
            }
            if (ShouldDelaySourceRetry(channel.Id, status.State)) return;
            if (_automaticRetryNotBefore.TryGetValue(channel.Id, out var retryAt) && retryAt > DateTime.UtcNow)
                return;
            if (_sessions.ContainsKey(channel.Id))
                await StopSessionAsync(channel.Id);
            if (IsAutoSleepChannel(channel))
            {
                Globals.UpdateState(channel.Id, ChannelState.Starting);
                Globals.UpdateStatus(channel.Id, "正在唤醒", ConsoleColor.Cyan);
            }
            await StartSingleChannelCoreAsync(channel, status, ct);
        }
        finally
        {
            startLock.Release();
        }
    }

    internal Task StartSingleChannelCoreAsync(ChannelConfig channel, ChannelStatus status, CancellationToken ct) =>
        StartSingleChannelGuardedAsync(channel, status, ct, expectedFingerprint: null);

    private async Task StartSingleChannelGuardedAsync(ChannelConfig channel, ChannelStatus status, CancellationToken ct,
        string? expectedFingerprint)
    {
        string channelHlsDir = Path.Combine(Globals.HLS_FULL_PATH, channel.Id);
        try
        {
            Directory.CreateDirectory(channelHlsDir);
            RemovePublishedPlaylist(channel.Id);
            CleanupOldHlsArtifacts(channelHlsDir);
            Globals.M3u8Cache.TryRemove(channel.Id, out _);
        }
        catch (Exception ex)
        {
            Globals.CancelContinuityRecovery(channel.Id, clearDegraded: false);
            Globals.RecordError(channel.Id);
            if (channel.Platform == "youtube")
                _probeSchedule.Record(channel, ChannelState.Error, DateTime.UtcNow);
            LogLifecycle(channel.Id, "start-failed", "reason=hls-directory");
            Globals.UpdateStatus(channel.Id, $"无法清理目录: {ex.Message}", ConsoleColor.Red);
            Globals.UpdateState(channel.Id, ChannelState.Error);
            return;
        }

        Globals.UpdateStatus(channel.Id, "正在获取直播源...", ConsoleColor.DarkGray);

        var sourceOwner = GetEnabledChannel(channel.Id);
        string fingerprint = expectedFingerprint ?? SourceFingerprint(channel);
        var (sourceStreamUrl, error, youtube) = await GetSourceStreamUrlAsync(channel, ct, preparePlayback: true);
        // A player leaving during YouTube discovery is not an upstream failure for other viewers.
        if (ct.IsCancellationRequested && (IsAutoSleepChannel(channel) ||
            string.Equals(channel.Platform, "youtube", StringComparison.OrdinalIgnoreCase)))
        {
            if (CanPublishSourceLookup(status, sourceOwner, fingerprint) &&
                status.State is ChannelState.Starting or ChannelState.Restarting)
            {
                Globals.UpdateState(channel.Id, ChannelState.Checking);
                Globals.UpdateStatus(channel.Id, "检测中...", ConsoleColor.DarkGray);
            }
            return;
        }
        // A tune-in can outlive an edit, disable or removal. Publish no offline verdict for the obsolete source.
        if (string.IsNullOrEmpty(sourceStreamUrl) && !CanPublishSourceLookup(status, sourceOwner, fingerprint)) return;
        bool isOfflineResult = IsOfflineResult(error);
        Globals.RecordProbe(channel.Id, isOfflineResult);

        if (string.IsNullOrEmpty(sourceStreamUrl))
        {
            if (isOfflineResult)
            {
                ResetYouTubeSource(channel.Id);
                var closed = ClosedSourceStatus(error);
                status.RetryCount = 0;
                _probeSchedule.Record(channel, closed.State, DateTime.UtcNow);
                Globals.UpdateState(channel.Id, closed.State);
                Globals.UpdateStatus(channel.Id, closed.Message, ConsoleColor.DarkYellow);
            }
            else
            {
                ReportSourceError(channel, error, incrementRetry: true);
            }

            Globals.CancelContinuityRecovery(channel.Id, clearDegraded: isOfflineResult);
            return;
        }

        Globals.UpdateStatus(channel.Id, "成功获取源，正在启动 FFmpeg...", ConsoleColor.Cyan);

        string inputUrl = sourceStreamUrl;
        bool useHuyaFlv = false;
        if (channel.Platform?.ToLower() == "huya")
        {
            if (Globals.Extractors.TryGetValue(channel.Id, out var rawHuyaForInput) &&
                rawHuyaForInput is HuyaExtractor huyaForInput &&
                huyaForInput.SelectedLine is { HasFlv: true })
            {
                inputUrl = $"http://127.0.0.1:{Globals.HTTP_PORT}/huya-flv/{channel.Id}";
                useHuyaFlv = true;
            }
            else
            {
                inputUrl = $"http://127.0.0.1:{Globals.HTTP_PORT}/huya-source/{channel.Id}/stream.m3u8";
            }
        }

        lock (_sessionLifecycleLock)
        {
            // 源解析期间可能已点击退出。创建和发布会话必须与关闭封口互斥。
            if (_stopping || ct.IsCancellationRequested) return;
            if (!CanPublishSourceLookup(status, sourceOwner, fingerprint)) return;
            if (sourceOwner != null && IsAutoSleepChannel(sourceOwner) &&
                !HasDemand(channel.Id, Globals.Config.IdleTimeoutSeconds)) return;
            string sessionId = Guid.NewGuid().ToString("N");
            long generation = 0;
            if (string.Equals(channel.Platform, "huya", StringComparison.OrdinalIgnoreCase) &&
                Globals.Extractors.TryGetValue(channel.Id, out var raw) && raw is HuyaExtractor huya &&
                huya.SelectedLine is { } selected)
            {
                var state = GetHuyaLineState(channel);
                lock (state) generation = state.BindSession(sessionId, selected.Key, DateTime.UtcNow);
            }
            var newSession = CreateSession(channel.Id, inputUrl, channelHlsDir, channel.Platform ?? "", sessionId, generation, youtube,
                isHuyaFlv: useHuyaFlv);
            if (newSession != null)
            {
                _probeSchedule.Record(channel, ChannelState.Starting, DateTime.UtcNow);
                _sessions[channel.Id] = newSession;
                if (newSession.IsHuyaFlv)
                {
                    // A fresh FLV connection starts a new timeline. Wake the recovery loop on EOF.
                    newSession.Process.Exited += (_, _) =>
                    {
                        if (_sessions.TryGetValue(channel.Id, out var active) && ReferenceEquals(active, newSession))
                            NotifyConfigChanged();
                    };
                    newSession.Process.EnableRaisingEvents = true;
                }
                Globals.BindContinuityRecoverySession(channel.Id, newSession.SessionId);
                Globals.UpdateState(channel.Id, ChannelState.Starting);
                Globals.UpdateStatus(channel.Id, "已启动推流", ConsoleColor.Green);
                var metrics = Globals.Metrics.GetOrAdd(channel.Id, _ => new ChannelMetrics());
                lock (metrics) metrics.StartCount++;
                LogLifecycle(channel.Id, "started", $"pid={newSession.Process.Id}");
                if (Globals.Extractors.TryGetValue(channel.Id, out var startedExtractor) &&
                    startedExtractor is HuyaExtractor startedHuya && startedHuya.SelectedLine is { } startedLine)
                {
                    string transport = newSession.IsHuyaFlv ? "flv" : "hls";
                    LogHuyaEvent(channel.Id, "line-bound",
                        $"session={ShortSessionId(newSession.SessionId)} generation={newSession.RouteGeneration} line={startedLine} transport={transport}");
                }
            }
            else
            {
                Globals.CancelContinuityRecovery(channel.Id, clearDegraded: false);
                Globals.RecordError(channel.Id);
                _probeSchedule.Record(channel, ChannelState.Error, DateTime.UtcNow);
                if (youtube?.Reused == true) ResetYouTubeSource(channel.Id);
                LogLifecycle(channel.Id, "start-failed", "reason=ffmpeg-process");
                Globals.UpdateStatus(channel.Id, "FFmpeg 进程启动失败", ConsoleColor.Red);
                Globals.UpdateState(channel.Id, ChannelState.Error);
            }
        }
    }

    private async Task<(string? Url, string? Error, YouTubeLiveSource? YouTube)> GetSourceStreamUrlAsync(ChannelConfig channel, CancellationToken ct,
        bool preparePlayback = false)
    {
        try
        {
            if (string.Equals(channel.Platform, "youtube", StringComparison.OrdinalIgnoreCase))
            {
                var source = preparePlayback ? await OpenYouTubeSourceAsync(channel, ct)
                    : await _resolveYouTube(channel, ct);
                if (preparePlayback)
                {
                    string transport = source.FragmentInput != null ? "fragments" :
                        source.Video.RepresentationId != null ? "dash" : "hls";
                    LogHuyaEvent(channel.Id, "youtube-input",
                        $"quality={source.Quality} transport={transport} metadata={(source.Reused ? "cached" : "fresh")}");
                }
                if (preparePlayback && !YouTubeFfmpeg.CanCopyVideo(source.Video.Codec) && FFMPEG_EXE_PATH != null)
                    await Task.Run(() => YouTubeFfmpeg.WarmUp(FFMPEG_EXE_PATH, source), ct);
                return (source.Video.Url, null, source);
            }
            var lineState = string.Equals(channel.Platform, "huya", StringComparison.OrdinalIgnoreCase)
                ? GetHuyaLineState(channel) : null;
            if (!Globals.Extractors.TryGetValue(channel.Id, out var extractor))
            {
                extractor = channel.Platform?.ToLower() switch
                {
                    "bilibili" => new BilibiliExtractor(channel.Cookies),
                    "huya"     => new HuyaExtractor(channel.Cookies),
                    "douyu"    => new DouyuExtractor(channel.Cookies),
                    _          => throw new Exception($"未知的平台: {channel.Platform}")
                };
                Globals.Extractors[channel.Id] = extractor;
            }

            string? url = await extractor.GetStreamUrlAsync(channel.Url ?? "", channel.Quality ?? "OD");
            if (lineState != null && extractor is HuyaExtractor huya)
            {
                lock (lineState)
                {
                    if (lineState.SelectedLineKey is { } preferred) huya.TrySelectLine(preferred);
                    url = huya.GetFreshUrl();
                }
            }
            return !string.IsNullOrEmpty(url)
                ? (url, null, null)
                : (null, "解析器未返回直播流地址", null);
        }
        catch (OperationCanceledException)
        {
            return (null, "操作已取消", null);
        }
        catch (Exception ex)
        {
            return (null, $"解析失败: {ex.Message}", null);
        }
    }

    private StreamingSession? CreateSession(string channelId, string sourceStreamUrl, string channelHlsDir, string platform,
        string? sessionId = null, long routeGeneration = 0, YouTubeLiveSource? youtube = null,
        bool isHuyaFlv = false)
    {
        string m3u8Path = Path.Combine(channelHlsDir, "stream.m3u8");
        sessionId ??= Guid.NewGuid().ToString("N");
        string segmentPath = Path.Combine(channelHlsDir, $"segment_{sessionId}_%010d.ts");
        string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        string referer = (platform ?? "").ToLower() switch
        {
            "bilibili" => "https://live.bilibili.com/",
            "huya"     => "https://www.huya.com/",
            "douyu"    => "https://www.douyu.com/",
            _          => "https://www.huya.com/"
        };

        var psi = new ProcessStartInfo
        {
            FileName = FFMPEG_EXE_PATH,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };

        // ArgumentList 逐项传参，避免 URL、路径或 HTTP 头中的引号/空格被二次解析。
        // FFmpeg 的 -headers 要求以真实 CRLF 结尾；字面量 "\\r\\n" 会产生启动警告。
        bool retryHuyaSegments = !isHuyaFlv && string.Equals(platform, "huya", StringComparison.OrdinalIgnoreCase) && HuyaSegmentRetrySupported.Value;
        var fragmentInput = youtube?.FragmentInput;
        if (fragmentInput != null) youtube = fragmentInput.Register(youtube!, Globals.HTTP_PORT, NotifyConfigChanged);
        string[] inputs;
        try
        {
            inputs = youtube != null ? YouTubeFfmpeg.BuildMediaArguments(youtube, FFMPEG_EXE_PATH) :
        [
            "-fflags", "+genpts+discardcorrupt", "-err_detect", "ignore_err",
            .. FfmpegInputOptions.ForPlatform(platform, retryHuyaSegments, isFlvInput: isHuyaFlv),
            "-headers", $"Referer: {referer}\r\n",
            "-user_agent", userAgent,
            "-i", sourceStreamUrl,
            "-c:v", "copy", "-c:a", "copy"
            ];
        }
        catch
        {
            fragmentInput?.Dispose();
            throw;
        }
        string[] arguments =
        [
            "-hide_banner", "-nostats", "-loglevel", "warning", .. inputs, "-sn",
            "-f", "hls", "-hls_time", "3", "-hls_list_size", "15",
            "-hls_allow_cache", "0",
            "-hls_start_number_source", "epoch",
            "-hls_segment_filename", segmentPath,
            "-hls_flags", "temp_file+discont_start+program_date_time",
            m3u8Path
        ];
        foreach (string argument in arguments)
            psi.ArgumentList.Add(argument);

        Process? process = null;
        try
        {
            string logFilePath = PrepareFfmpegLogPath(channelHlsDir);
            process = Process.Start(psi);
            if (process == null)
            {
                fragmentInput?.Dispose();
                return null;
            }
            return new StreamingSession(channelId, process, logFilePath, EnqueueMediaFault, sessionId, routeGeneration,
                youtube: youtube != null, inputLease: fragmentInput, retryHuyaSegments: retryHuyaSegments, isHuyaFlv: isHuyaFlv,
                reusedYouTubeSource: youtube?.Reused == true, transcodeYouTube: youtube != null && !YouTubeFfmpeg.CanCopyVideo(youtube.Video.Codec));
        }
        catch
        {
            fragmentInput?.Dispose();
            try
            {
                if (process != null && !process.HasExited)
                    process.Kill(entireProcessTree: true);
                process?.Dispose();
            }
            catch { }
            return null;
        }
    }

    private static string PrepareFfmpegLogPath(string channelHlsDir)
    {
        string activePath = Path.Combine(channelHlsDir, "ffmpeg.log");
        string previousPath = Path.Combine(channelHlsDir, "ffmpeg.previous.log");
        try
        {
            if (File.Exists(activePath))
                File.Move(activePath, previousPath, overwrite: true);
            return activePath;
        }
        catch
        {
            // 极端情况下旧句柄仍未释放，绝不能为启动新会话而截断旧日志。
            string fallbackPath = Path.Combine(
                channelHlsDir,
                $"ffmpeg.session-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.log");
            try
            {
                foreach (string oldFallback in Directory.GetFiles(channelHlsDir, "ffmpeg.session-*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Skip(1))
                {
                    try { File.Delete(oldFallback); } catch { }
                }
            }
            catch { }
            return fallbackPath;
        }
    }

    private Task StopAllSessionsAsync()
    {
        lock (_sessionLifecycleLock)
        {
            _stopping = true;
            // StopAsync 与 ExecuteAsync.finally 等待同一次完整清理。
            return _shutdownTask ??= StopSessionsCoreAsync();
        }
    }

    private async Task StopSessionsCoreAsync()
    {
        var demandStarts = StopDemandStartsAsync();
        FlushPlaybackCheckpoints();
        _huyaProbeStop.Cancel();
        var probes = _allHuyaProbeJobs.Values.ToArray();
        await Task.WhenAll(probes.Select(job => job.Task)).ConfigureAwait(false);
        foreach (var job in probes) job.Cancellation.Dispose();
        _huyaProbeJobs.Clear();
        _allHuyaProbeJobs.Clear();
        _huyaProbeClient.Dispose();
        var ids = _sessions.Keys.ToArray();
        foreach (var id in ids)
            await StopSessionAsync(id).ConfigureAwait(false);
        // 另一个请求可能已将会话移出字典，但日志/进程资源尚在释放。
        Task[] pending;
        lock (_sessionLifecycleLock) pending = _pendingSessionDisposals.ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        await demandStarts.ConfigureAwait(false);
    }
}

/// <summary>
/// 有界媒体故障证据快照。diagnostics 位于 HLS 目录（容器 tmpfs 中可跨频道进程重启保留，
/// 但不会承诺跨容器重建持久化）。所有递归清理前都重新验证路径仍位于安全根目录。
/// </summary>
public static class MediaDiagnostics
{
    private const int MaxSnapshotsPerChannel = 2;
    private const long MaxSnapshotBytes = 24L * 1024 * 1024;
    private const long MaxChannelBytes = 40L * 1024 * 1024;
    private const long MaxGlobalBytes = 96L * 1024 * 1024;
    private const long MaxTextFileBytes = 512L * 1024;
    private const long MaxLogFileBytes = 2L * 1024 * 1024 + 4096;
    private const long MaxSegmentFileBytes = 6L * 1024 * 1024;
    private const int MaxSegments = 6;

    public static async Task<string?> CaptureAsync(
        string channelId,
        StreamingSession session,
        MediaFaultSignal signal,
        CancellationToken cancellationToken)
    {
        if (!TryResolveChannelDirectory(channelId, out string channelDirectory))
            return null;

        string? diagnosticsRoot = null;
        try
        {
            diagnosticsRoot = Path.Combine(channelDirectory, "diagnostics");
            if (!IsWithinRoot(diagnosticsRoot, channelDirectory)) return null;
            Directory.CreateDirectory(diagnosticsRoot);

            string safeCategory = SanitizeFileComponent(signal.Category);
            string shortSessionId = session.SessionId.Length <= 12 ? session.SessionId : session.SessionId[..12];
            string snapshotName = $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{shortSessionId}-{safeCategory}";
            string snapshotDirectory = Path.Combine(diagnosticsRoot, snapshotName);
            if (!IsWithinRoot(snapshotDirectory, diagnosticsRoot)) return null;
            Directory.CreateDirectory(snapshotDirectory);

            long remainingBytes = MaxSnapshotBytes;
            string eventJson = JsonSerializer.Serialize(new
            {
                capturedAtUtc = DateTime.UtcNow,
                signal.OccurredAtUtc,
                signal.ChannelId,
                signal.SessionId,
                signal.ProcessId,
                kind = signal.Kind.ToString(),
                signal.Category,
                signal.Detail,
                recoveryDecision = "triggered",
                limits = new
                {
                    maxSnapshotBytes = MaxSnapshotBytes,
                    maxSegments = MaxSegments,
                    maxSnapshotsPerChannel = MaxSnapshotsPerChannel
                }
            }, new JsonSerializerOptions { WriteIndented = true });
            remainingBytes -= await WriteTextBoundedAsync(
                Path.Combine(snapshotDirectory, "event.json"), eventJson, Math.Min(MaxTextFileBytes, remainingBytes), cancellationToken);

            if (Globals.M3u8Cache.TryGetValue(channelId, out var sourceCache))
            {
                // 优先写入引发本次恢复的精确故障前/故障时清单；若尚无故障快照则回退到当前缓存。
                string currentRawEvidence = string.IsNullOrEmpty(sourceCache.FaultRawContent)
                    ? sourceCache.RawContent
                    : sourceCache.FaultRawContent;
                string currentRewrittenEvidence = string.IsNullOrEmpty(sourceCache.FaultContent)
                    ? sourceCache.Content
                    : sourceCache.FaultContent;
                string previousRawEvidence = string.IsNullOrEmpty(sourceCache.FaultPreviousRawContent)
                    ? sourceCache.PreviousRawContent
                    : sourceCache.FaultPreviousRawContent;
                string previousRewrittenEvidence = string.IsNullOrEmpty(sourceCache.FaultPreviousContent)
                    ? sourceCache.PreviousContent
                    : sourceCache.FaultPreviousContent;
                remainingBytes -= await WriteTextBoundedAsync(
                    Path.Combine(snapshotDirectory, "source-current.raw.m3u8"),
                    currentRawEvidence,
                    Math.Min(MaxTextFileBytes, remainingBytes),
                    cancellationToken);
                remainingBytes -= await WriteTextBoundedAsync(
                    Path.Combine(snapshotDirectory, "source-current.rewritten.m3u8"),
                    currentRewrittenEvidence,
                    Math.Min(MaxTextFileBytes, remainingBytes),
                    cancellationToken);
                remainingBytes -= await WriteTextBoundedAsync(
                    Path.Combine(snapshotDirectory, "source-previous.raw.m3u8"),
                    previousRawEvidence,
                    Math.Min(MaxTextFileBytes, remainingBytes),
                    cancellationToken);
                remainingBytes -= await WriteTextBoundedAsync(
                    Path.Combine(snapshotDirectory, "source-previous.rewritten.m3u8"),
                    previousRewrittenEvidence,
                    Math.Min(MaxTextFileBytes, remainingBytes),
                    cancellationToken);
            }

            string outputPlaylistPath = Path.Combine(channelDirectory, "stream.m3u8");
            string outputPlaylist = await ReadTextBoundedAsync(outputPlaylistPath, MaxTextFileBytes, cancellationToken);
            remainingBytes -= await WriteTextBoundedAsync(
                Path.Combine(snapshotDirectory, "output-stream.m3u8"),
                outputPlaylist,
                Math.Min(MaxTextFileBytes, remainingBytes),
                cancellationToken);
            remainingBytes -= await CopyFileBoundedAsync(
                session.LogFilePath,
                Path.Combine(snapshotDirectory, "ffmpeg.log"),
                Math.Min(MaxLogFileBytes, remainingBytes),
                cancellationToken);
            remainingBytes -= await WriteTextBoundedAsync(
                Path.Combine(snapshotDirectory, "ffmpeg.recent.log"),
                session.GetRecentStderrTail(),
                Math.Min(256L * 1024, remainingBytes),
                cancellationToken);

            if (remainingBytes > 0 && !string.IsNullOrWhiteSpace(outputPlaylist))
            {
                string segmentDirectory = Path.Combine(snapshotDirectory, "segments");
                Directory.CreateDirectory(segmentDirectory);
                foreach (string fileName in GetReferencedLocalSegments(outputPlaylist).TakeLast(MaxSegments))
                {
                    if (remainingBytes <= 0) break;
                    string sourcePath = Path.GetFullPath(Path.Combine(channelDirectory, fileName));
                    if (!IsWithinRoot(sourcePath, channelDirectory) ||
                        !string.Equals(Path.GetFileName(sourcePath), fileName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    long copied = await CopyFileBoundedAsync(
                        sourcePath,
                        Path.Combine(segmentDirectory, fileName),
                        Math.Min(Math.Min(MaxSegmentFileBytes, remainingBytes), MaxSnapshotBytes),
                        cancellationToken);
                    remainingBytes -= copied;
                }
            }

            try { Directory.SetLastWriteTimeUtc(snapshotDirectory, DateTime.UtcNow); } catch { }
            EnforceRetentionBounds(diagnosticsRoot);
            return snapshotDirectory;
        }
        catch
        {
            if (diagnosticsRoot != null) EnforceRetentionBounds(diagnosticsRoot);
            return null;
        }
    }

    private static IEnumerable<string> GetReferencedLocalSegments(string playlist)
    {
        foreach (string rawLine in playlist.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            string pathOnly = line.Split('?', 2)[0];
            string fileName = Path.GetFileName(pathOnly.Replace('/', Path.DirectorySeparatorChar));
            if (fileName.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(fileName, pathOnly, StringComparison.OrdinalIgnoreCase))
                yield return fileName;
        }
    }

    private static async Task<string> ReadTextBoundedAsync(
        string path,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16 * 1024,
                useAsync: true);
            int length = (int)Math.Min(maxBytes, stream.Length);
            byte[] buffer = new byte[length];
            int read = 0;
            while (read < buffer.Length)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
                if (count == 0) break;
                read += count;
            }
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch { return ""; }
    }

    private static async Task<long> WriteTextBoundedAsync(
        string path,
        string content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(content)) return 0;
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        int length = (int)Math.Min(Math.Min(bytes.LongLength, maxBytes), int.MaxValue);
        await File.WriteAllBytesAsync(path, bytes.AsMemory(0, length), cancellationToken);
        return length;
    }

    private static async Task<long> CopyFileBoundedAsync(
        string sourcePath,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (maxBytes <= 0) return 0;
        try
        {
            var info = new FileInfo(sourcePath);
            if (!info.Exists || info.Length <= 0 || info.Length > maxBytes) return 0;

            using var source = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                useAsync: true);
            using var destination = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 64 * 1024,
                useAsync: true);
            await source.CopyToAsync(destination, 64 * 1024, cancellationToken);
            return source.Length;
        }
        catch { return 0; }
    }

    private static void EnforceRetentionBounds(string diagnosticsRoot)
    {
        try
        {
            var channelSnapshots = Directory.GetDirectories(diagnosticsRoot)
                .Select(path => new SnapshotDirectory(path, GetDirectorySize(path), GetSafeLastWriteTime(path)))
                .OrderByDescending(item => item.LastWriteUtc)
                .ToList();
            long retainedBytes = 0;
            for (int index = 0; index < channelSnapshots.Count; index++)
            {
                SnapshotDirectory snapshot = channelSnapshots[index];
                bool retain = index < MaxSnapshotsPerChannel && retainedBytes + snapshot.Size <= MaxChannelBytes;
                if (retain)
                    retainedBytes += snapshot.Size;
                else
                    DeleteDirectorySafely(snapshot.Path);
            }

            string hlsRoot = Path.GetFullPath(Globals.HLS_FULL_PATH);
            var globalSnapshots = new List<SnapshotDirectory>();
            foreach (string channelDiagnostics in Directory.GetDirectories(
                hlsRoot,
                "diagnostics",
                SearchOption.AllDirectories))
            {
                if (!Directory.Exists(channelDiagnostics) || !IsWithinRoot(channelDiagnostics, hlsRoot)) continue;
                foreach (string snapshotPath in Directory.GetDirectories(channelDiagnostics))
                    globalSnapshots.Add(new SnapshotDirectory(
                        snapshotPath,
                        GetDirectorySize(snapshotPath),
                        GetSafeLastWriteTime(snapshotPath)));
            }

            long globalBytes = globalSnapshots.Sum(item => item.Size);
            foreach (SnapshotDirectory snapshot in globalSnapshots.OrderBy(item => item.LastWriteUtc))
            {
                if (globalBytes <= MaxGlobalBytes) break;
                DeleteDirectorySafely(snapshot.Path);
                globalBytes -= snapshot.Size;
            }
        }
        catch { }
    }

    private static long GetDirectorySize(string path)
    {
        try
        {
            long total = 0;
            foreach (string file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
            return total;
        }
        catch { return 0; }
    }

    private static DateTime GetSafeLastWriteTime(string path)
    {
        try { return Directory.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static void DeleteDirectorySafely(string path)
    {
        try
        {
            string hlsRoot = Path.GetFullPath(Globals.HLS_FULL_PATH);
            string fullPath = Path.GetFullPath(path);
            if (IsWithinRoot(fullPath, hlsRoot) && !string.Equals(fullPath, hlsRoot, PathComparison))
                Directory.Delete(fullPath, recursive: true);
        }
        catch { }
    }

    private static bool TryResolveChannelDirectory(string channelId, out string channelDirectory)
    {
        channelDirectory = "";
        try
        {
            string hlsRoot = Path.GetFullPath(Globals.HLS_FULL_PATH);
            channelDirectory = Path.GetFullPath(Path.Combine(hlsRoot, channelId));
            return !string.IsNullOrWhiteSpace(channelId) && IsWithinRoot(channelDirectory, hlsRoot);
        }
        catch
        {
            channelDirectory = "";
            return false;
        }
    }

    private static bool IsWithinRoot(string candidate, string root)
    {
        string fullCandidate = Path.GetFullPath(candidate);
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(fullRoot, PathComparison);
    }

    private static string SanitizeFileComponent(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, 48));
        foreach (char character in value)
        {
            if (builder.Length >= 48) break;
            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '-');
        }
        return builder.Length == 0 ? "media-fault" : builder.ToString();
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record SnapshotDirectory(string Path, long Size, DateTime LastWriteUtc);
}

/// <summary>
/// 封装单次 FFmpeg 推流会话的所有资源，确保可靠释放。
/// 解决了旧版本中 StreamWriter / SemaphoreSlim 每次重启后无法释放的泄漏问题。
/// </summary>
public sealed class StreamingSession : IAsyncDisposable
{
    internal PlaybackCompatibility Compatibility { get; } = new();
    private readonly OutputQualityProbe? _outputQuality;
    private readonly CancellationToken _sessionToken;
    internal string? ReadOutputQuality(string ffmpeg, string directory) =>
        _outputQuality?.Read(ffmpeg, directory, SessionId, _sessionToken);
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private const long MaxRecentStderrBytes = 256 * 1024;
    private const long SupportingTimestampDiscontinuityMicroseconds = 1_000_000;
    private const long LargeTimestampDiscontinuityMicroseconds = 5_000_000;
    private static readonly Regex TimestampDiscontinuityRegex = new(
        @"timestamp discontinuity.*?:\s*(?<delta>-?\d+)\s*,\s*new offset[=:]\s*(?<offset>-?\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SegmentSkipRegex = new(
        @"\bskipping\s+(?<count>\d+)\s+segments?\s+ahead\b(?<expired>,\s*expired from playlists?\b)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NonMonotonicDtsRegex = new(
        @"Non-monotonic DTS.*?previous:\s*(?<previous>-?\d+)\s*,\s*current:\s*(?<current>-?\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string ChannelId { get; }
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public long RouteGeneration { get; }
    public string LogFilePath { get; }
    private readonly IDisposable? _inputLease;
    private volatile bool _youtubeHttpDenied;
    internal bool YouTubeSourceExpired => _youtubeHttpDenied || _inputLease is YouTubeLiveInput { SourceExpired: true };
    internal bool ReusedYouTubeSource { get; }
    internal bool PublishedYouTubeMedia { get; set; }
    internal bool IsYouTube => _outputQuality != null;
    internal YouTubePerformanceGuard? YouTubePerformance { get; }
    internal bool IsHuyaFlv { get; }
    public Process Process { get; }
    public int ProcessId => _processId;
    public DateTime CreatedAtUtc { get; } = DateTime.UtcNow;
    private readonly int _processId;
    private readonly Action<MediaFaultSignal> _faultSink;
    private readonly MediaTransportFaultParser _transportFaultParser;
    private readonly HuyaPlaylistExitEvidence _playlistExitEvidence = new();
    private readonly StreamWriter _logWriter;
    private readonly SemaphoreSlim _logSemaphore;
    private readonly CancellationTokenSource _cts;
    private readonly Task _stderrTask;
    private readonly Task _stdoutTask;
    private readonly ConcurrentQueue<string> _recentStderrLines = new();
    private long _loggedBytes;
    private long _recentStderrBytes;
    private bool _limitNoticeWritten;
    private int _logWriteDisabled;
    private int _logWriteFailureReported;

    public StreamingSession(
        string channelId,
        Process process,
        string logFilePath,
        Action<MediaFaultSignal> faultSink,
        string? sessionId = null,
        long routeGeneration = 0, bool youtube = false, IDisposable? inputLease = null, bool retryHuyaSegments = false,
        bool isHuyaFlv = false, bool reusedYouTubeSource = false, bool transcodeYouTube = false)
    {
        ChannelId = channelId;
        if (sessionId != null) SessionId = sessionId;
        RouteGeneration = routeGeneration;
        _inputLease = inputLease;
        IsHuyaFlv = isHuyaFlv;
        ReusedYouTubeSource = reusedYouTubeSource;
        YouTubePerformance = transcodeYouTube ? new() : null;
        _transportFaultParser = new(retryHuyaSegments);
        _outputQuality = youtube ? new() : null;
        Process = process;
        _processId = process.Id;
        LogFilePath = logFilePath;
        _faultSink = faultSink;
        var logStream = new FileStream(logFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _logWriter = new StreamWriter(logStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        _logSemaphore = new SemaphoreSlim(1, 1);
        _cts = new CancellationTokenSource();
        _sessionToken = _cts.Token;
        _stderrTask = Task.Run(() => DrainReaderAsync(process.StandardError, inspectMediaFaults: true, _cts.Token));
        _stdoutTask = Task.Run(() => DrainReaderAsync(process.StandardOutput, inspectMediaFaults: false, _cts.Token));
    }

    private async Task DrainReaderAsync(StreamReader reader, bool inspectMediaFaults, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct);
                if (line == null) break;
                // Classification only publishes event types, numbers and sequence IDs.
                // Inspect the original text before discarding sensitive upstream diagnostics.
                if (inspectMediaFaults)
                {
                    if (RouteGeneration > 0) _playlistExitEvidence.Observe(line, DateTime.UtcNow);
                    InspectMediaFaultLine(line);
                }
                if (_outputQuality != null)
                {
                    line = YouTubeFfmpeg.SafeDiagnostic(line);
                    if (line == null) continue;
                    if (inspectMediaFaults && YouTubeFfmpeg.IsAccessDeniedDiagnostic(line))
                        _youtubeHttpDenied = true;
                }

                // 回调只做无阻塞入队；严禁在 reader 内停止当前会话，否则 DisposeAsync 会等待自身。
                // 分类先于日志 I/O，即使 tmpfs 写入失败也必须继续排空 stderr，防止 FFmpeg 管道阻塞。
                if (inspectMediaFaults)
                {
                    RecordRecentStderr(line);
                }

                if (Volatile.Read(ref _logWriteDisabled) != 0) continue;
                bool semaphoreTaken = false;
                try
                {
                    await _logSemaphore.WaitAsync(ct);
                    semaphoreTaken = true;
                    long lineBytes = Encoding.UTF8.GetByteCount(line) + 1L;
                    if (_loggedBytes + lineBytes <= MaxLogBytes)
                    {
                        await _logWriter.WriteLineAsync(line.AsMemory(), ct);
                        _loggedBytes += lineBytes;
                    }
                    else if (!_limitNoticeWritten)
                    {
                        const string notice = "[LiveStreamGateway] FFmpeg 日志达到 2 MiB 上限，后续输出已丢弃。";
                        await _logWriter.WriteLineAsync(notice.AsMemory(), ct);
                        _limitNoticeWritten = true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _logWriteDisabled, 1);
                    if (Interlocked.Exchange(ref _logWriteFailureReported, 1) == 0)
                    {
                        Console.WriteLine(
                            $"[StreamLifecycle] channel={SafeLogValue(ChannelId)} event=ffmpeg-log-disabled " +
                            $"sessionId={ShortSessionId(SessionId)} pid={_processId} error={ex.GetType().Name}");
                    }
                }
                finally
                {
                    if (semaphoreTaken) _logSemaphore.Release();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            try
            {
                await _logSemaphore.WaitAsync(CancellationToken.None);
                try { await _logWriter.FlushAsync(CancellationToken.None); } finally { _logSemaphore.Release(); }
            }
            catch { }
        }
    }

    private static string SafeLogValue(string value)
    {
        string safe = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return safe.Length <= 120 ? safe : safe[..120];
    }

    private static string ShortSessionId(string sessionId) =>
        sessionId.Length <= 12 ? sessionId : sessionId[..12];

    private void RecordRecentStderr(string line)
    {
        _recentStderrLines.Enqueue(line);
        Interlocked.Add(ref _recentStderrBytes, Encoding.UTF8.GetByteCount(line) + 1L);
        while (Volatile.Read(ref _recentStderrBytes) > MaxRecentStderrBytes &&
            _recentStderrLines.TryDequeue(out string? removed))
        {
            Interlocked.Add(ref _recentStderrBytes, -(Encoding.UTF8.GetByteCount(removed) + 1L));
        }
    }

    public string GetRecentStderrTail() => string.Join(Environment.NewLine, _recentStderrLines.ToArray());

    internal async Task<bool> HasHuyaPlaylistTimeoutExitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (RouteGeneration <= 0 || !Process.HasExited) return false;
            var exit = Process.ExitTime.ToUniversalTime();
            int code = Process.ExitCode;
            // The OS can signal exit before stderr delivers the final HLS messages.
            // A stuck pipe or writer must not hold up the manager's normal recovery.
            await _stderrTask.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            return _playlistExitEvidence.MatchesExit(exit, code);
        }
        catch (TimeoutException) { return false; }
        catch (InvalidOperationException) { return false; } // Detached or concurrently disposed.
    }

    private void InspectMediaFaultLine(string line)
    {
        try
        {
            if (_transportFaultParser.Parse(line) is { } transport)
            {
                PublishFault(MediaFaultKind.TransportFailure, transport.Category,
                    "upstream-segment-transfer-failed", immediate: false, weight: 1,
                    segmentIdentity: transport.SegmentIdentity, finalSegmentLoss: transport.FinalSegmentLoss);
                return;
            }
            Match timestampMatch = TimestampDiscontinuityRegex.Match(line);
            if (timestampMatch.Success &&
                long.TryParse(timestampMatch.Groups["delta"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long delta) &&
                long.TryParse(timestampMatch.Groups["offset"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long offset) &&
                (delta <= -SupportingTimestampDiscontinuityMicroseconds || delta >= SupportingTimestampDiscontinuityMicroseconds))
            {
                bool isLarge = delta <= -LargeTimestampDiscontinuityMicroseconds ||
                    delta >= LargeTimestampDiscontinuityMicroseconds;
                PublishFault(
                    MediaFaultKind.TimestampDiscontinuity,
                    isLarge ? "large-timestamp-discontinuity" : "timestamp-discontinuity",
                    $"deltaUs={delta.ToString(CultureInfo.InvariantCulture)} newOffsetUs={offset.ToString(CultureInfo.InvariantCulture)}",
                    immediate: false,
                    weight: 1);
                return;
            }

            if (TryParseSegmentSkip(line, out int count, out bool expired))
            {
                PublishFault(
                    MediaFaultKind.SegmentSkip,
                    "segment-skip",
                    $"skippedSegments={count}",
                    immediate: false,
                    weight: count,
                    expiredFromPlaylist: expired);
                return;
            }

            if (line.Contains("Non-monotonic DTS", StringComparison.OrdinalIgnoreCase))
            {
                Match dtsMatch = NonMonotonicDtsRegex.Match(line);
                string detail = dtsMatch.Success
                    ? $"previousDts={dtsMatch.Groups["previous"].Value} currentDts={dtsMatch.Groups["current"].Value}"
                    : "nonMonotonicDts=1";
                PublishFault(
                    MediaFaultKind.NonMonotonicDts,
                    "non-monotonic-dts",
                    detail,
                    immediate: false,
                    weight: 1);
            }
        }
        catch { }
    }

    internal static bool TryParseSegmentSkip(string line, out int count, out bool expired)
    {
        Match match = SegmentSkipRegex.Match(line);
        expired = match.Groups["expired"].Success;
        return int.TryParse(match.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out count) &&
            count > 0;
    }

    private void PublishFault(
        MediaFaultKind kind,
        string category,
        string detail,
        bool immediate,
        int weight,
        string? segmentIdentity = null,
        bool expiredFromPlaylist = false,
        bool finalSegmentLoss = false)
    {
        try
        {
            _faultSink(new MediaFaultSignal(
                ChannelId,
                SessionId,
                _processId,
                DateTime.UtcNow,
                kind,
                category,
                detail,
                immediate,
                weight,
                segmentIdentity,
                RouteGeneration,
                expiredFromPlaylist,
                finalSegmentLoss));
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        // 1. 取消日志任务
        Compatibility?.Release(close: true);
        _inputLease?.Dispose();
        try { _cts.Cancel(); } catch { }
        if (_outputQuality != null) await _outputQuality.Close().ConfigureAwait(false);

        // 2. 终止整个进程树并等待退出
        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                await Process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch { }

        // 3. 等待两个日志任务真正完成（确保 StreamWriter 不再被写入）
        try { await Task.WhenAll(_stderrTask, _stdoutTask).ConfigureAwait(false); } catch { }
        if (_inputLease is IAsyncDisposable asyncLease) await asyncLease.DisposeAsync().ConfigureAwait(false);

        // 4. 释放所有资源
        try { _cts.Dispose(); } catch { }
        try { _logSemaphore.Dispose(); } catch { }
        try { await _logWriter.DisposeAsync().ConfigureAwait(false); } catch { }
        try { Process.Dispose(); } catch { }
    }
}
