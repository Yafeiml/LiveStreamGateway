using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace LiveStreamGateway;

internal static class HuyaPlaylistEndpoint
{
    internal static async Task<IResult> HandleAsync(string channelId, HttpContext ctx, HttpClient upstream)
    {
        if (!AdminAuthService.IsLoopbackRequest(ctx))
            return Results.NotFound();

        // 同一频道的 fetch -> compare -> store 必须串行，否则较慢的旧响应可能覆盖较新的媒体序列，
        // 并把并发竞态误判成上游时间线回退。
        var refreshLock = Globals.HuyaRefreshLocks.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
        bool refreshLockTaken = false;
        var trace = new HuyaPlaylistDiagnostics();
        try
        {
            await refreshLock.WaitAsync(ctx.RequestAborted);
            refreshLockTaken = true;
            trace.LockAcquired();

            if (!Globals.Extractors.TryGetValue(channelId, out var extractor) || extractor is not HuyaExtractor huyaExtractor)
            {
                Console.WriteLine($"[代理错误] 找不到频道 {channelId} 的解析器。");
                return Results.NotFound("Channel extractor not found.");
            }

            var selected = huyaExtractor.SelectedLine;
            trace.SetLine(selected?.CdnType);
            string freshUrl = selected == null ? "" : huyaExtractor.GetFreshUrl(selected);
            if (string.IsNullOrEmpty(freshUrl))
            {
                Console.WriteLine($"[代理错误] 频道 {channelId} 的直播源元数据未初始化。");
                return Results.NotFound("Huya stream metadata not initialized.");
            }

            if (Globals.M3u8Cache.TryGetValue(channelId, out var cached) &&
                (DateTime.UtcNow - cached.FetchedAt).TotalSeconds < Globals.HUYA_M3U8_CACHE_TTL_SECONDS)
            {
                trace.UsedFreshCache(DateTime.UtcNow - cached.FetchedAt);
                return Results.Content(cached.Content, "application/vnd.apple.mpegurl");
            }

            var (m3u8Content, playlistUri) = await trace.FetchAsync(
                upstream, new Uri(freshUrl), null, ctx.RequestAborted);

            // 若是 Master Playlist，透明地拉取子播放列表
            if (m3u8Content.Contains("#EXT-X-STREAM-INF"))
            {
                string? subPlaylistReference = FindFirstHlsVariantReference(m3u8Content);
                if (string.IsNullOrWhiteSpace(subPlaylistReference) ||
                    !TryResolveHttpUri(playlistUri, subPlaylistReference, out var subPlaylistUri))
                {
                    return HuyaProxyFailure(channelId, trace, invalidPlaylist: true);
                }

                (m3u8Content, playlistUri) = await trace.FetchAsync(
                    upstream, subPlaylistUri!, playlistUri, ctx.RequestAborted);
            }

            if (!m3u8Content.Contains("#EXTM3U", StringComparison.Ordinal))
            {
                return HuyaProxyFailure(channelId, trace, invalidPlaylist: true);
            }

            var currentSnapshot = HlsPlaylistContinuity.Parse(m3u8Content, playlistUri);
            HlsContinuityAssessment continuity = HlsPlaylistContinuity.Compare(cached?.Snapshot, currentSnapshot);
            string finalContent = RewriteHlsPlaylistUris(m3u8Content, playlistUri);

            // 有跳段时补上解码边界并观察输出是否恢复；正常 last+1 前移无需标记，序号回退仍立即自愈。
            if (continuity.RequiresDiscontinuity && !currentSnapshot.HasLeadingDiscontinuity)
                finalContent = HlsPlaylistContinuity.InsertLeadingDiscontinuity(finalContent);

            DateTime fetchedAt = DateTime.UtcNow;
            DateTime previousLog = cached?.LastPlaylistLogUtc ?? DateTime.MinValue;
            trace.Succeeded(previousLog, fetchedAt);
            var newCacheEntry = new M3u8CacheEntry
            {
                Content = finalContent,
                RawContent = m3u8Content,
                PlaylistUri = playlistUri.GetLeftPart(UriPartial.Path),
                FetchedAt = fetchedAt,
                LastPlaylistLogUtc = trace.WriteLog ? fetchedAt : previousLog,
                Snapshot = currentSnapshot,
                PreviousRawContent = continuity.RequiresDiscontinuity ? cached?.RawContent ?? "" : "",
                PreviousContent = continuity.RequiresDiscontinuity ? cached?.Content ?? "" : "",
                // 管理器是异步消费异常信号的；在它生成快照前，FFmpeg 可能已经又拉取了一次正常清单。
                // 单独保留最近的故障前/故障时清单，防止证据被后续缓存刷新覆盖。
                FaultRawContent = continuity.RequiresDiscontinuity
                    ? m3u8Content
                    : cached?.FaultRawContent ?? "",
                FaultContent = continuity.RequiresDiscontinuity
                    ? finalContent
                    : cached?.FaultContent ?? "",
                FaultPreviousRawContent = continuity.RequiresDiscontinuity
                    ? cached?.RawContent ?? ""
                    : cached?.FaultPreviousRawContent ?? "",
                FaultPreviousContent = continuity.RequiresDiscontinuity
                    ? cached?.Content ?? ""
                    : cached?.FaultPreviousContent ?? ""
            };
            Globals.M3u8Cache[channelId] = newCacheEntry;

            if (continuity.RequiresDiscontinuity)
            {
                Console.WriteLine(
                    $"[HuyaContinuity] channel={SafeDiagnosticValue(channelId)} category={continuity.Category} " +
                    $"previousSequence={continuity.PreviousSequence?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} " +
                    $"currentSequence={continuity.CurrentSequence?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} " +
                    $"skipped={continuity.SkippedSegments} recovery={(continuity.RequiresImmediateRecovery ? "immediate" : "observe")}");
                Globals.StreamManager?.ReportHuyaContinuitySignal(channelId, continuity);
            }

            return Results.Content(finalContent, "application/vnd.apple.mpegurl");
        }
        catch (Exception) when (ctx.RequestAborted.IsCancellationRequested)
        {
            trace.ClientCancelled();
            return Results.StatusCode(499);
        }
        catch (Exception)
        {
            return HuyaProxyFailure(channelId, trace);
        }
        finally
        {
            if (refreshLockTaken) refreshLock.Release();
            if (trace.WriteLog) StreamManagerService.LogHuyaEvent(channelId, "playlist-refresh", trace.Format());
        }
    }

    private static string SafeDiagnosticValue(string? value)
    {
        string safe = (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return safe.Length <= 180 ? safe : safe[..180];
    }

    private static string? FindFirstHlsVariantReference(string playlist)
    {
        bool expectingVariant = false;
        foreach (string rawLine in playlist.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                expectingVariant = true;
                continue;
            }

            if (expectingVariant && line.Length > 0 && !line.StartsWith('#'))
                return line;
        }

        return null;
    }

    private static bool TryResolveHttpUri(Uri baseUri, string reference, out Uri? resolvedUri)
    {
        if (Uri.TryCreate(baseUri, reference, out var candidate) &&
            (candidate.Scheme == Uri.UriSchemeHttp || candidate.Scheme == Uri.UriSchemeHttps))
        {
            resolvedUri = candidate;
            return true;
        }

        resolvedUri = null;
        return false;
    }

    private static string RewriteHlsPlaylistUris(string playlist, Uri playlistUri)
    {
        var output = new StringBuilder();
        foreach (string rawLine in playlist.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
                continue;

            if (line.Length > 0 && !line.StartsWith('#'))
            {
                output.AppendLine(TryResolveHttpUri(playlistUri, line, out var resolved)
                    ? resolved!.AbsoluteUri
                    : line);
                continue;
            }

            const string uriMarker = "URI=\"";
            int markerIndex = line.IndexOf(uriMarker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex >= 0)
            {
                int valueStart = markerIndex + uriMarker.Length;
                int valueEnd = line.IndexOf('"', valueStart);
                if (valueEnd > valueStart)
                {
                    string reference = line[valueStart..valueEnd];
                    if (TryResolveHttpUri(playlistUri, reference, out var resolved))
                        line = string.Concat(line.AsSpan(0, valueStart), resolved!.AbsoluteUri, line.AsSpan(valueEnd));
                }
            }

            output.AppendLine(line);
        }

        return output.ToString();
    }

    private static IResult HuyaProxyFailure(string channelId, HuyaPlaylistDiagnostics trace, bool invalidPlaylist = false)
    {
        Globals.M3u8Cache.TryGetValue(channelId, out var cached);
        if (trace.UseCachedOnFailure(cached?.FetchedAt, DateTime.UtcNow, invalidPlaylist))
            return Results.Content(cached!.Content, "application/vnd.apple.mpegurl");
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }
}
