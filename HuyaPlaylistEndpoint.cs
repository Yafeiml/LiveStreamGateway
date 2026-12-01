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
                return Results.Content(HuyaPlaylistHistory.CachedContent(cached, DateTime.UtcNow), "application/vnd.apple.mpegurl");
            }

            string m3u8Content = "";
            Uri playlistUri = new(freshUrl), masterUri = playlistUri;
            Uri? pinnedChildUri = null;
            DateTime pinnedAtUtc = DateTime.MinValue;

            // 钉住当前已解析的边缘子清单（最多 20 分钟），避免每次刷新重打 TX 主调度引发双边缘序号脑裂；
            // 边缘报错、返回非法清单或过期时立即回退主调度重新解析。
            bool usedPinned = false;
            if (cached?.PinnedChildUri is { } existingPin &&
                string.Equals(cached.PinnedLineKey, selected?.Key, StringComparison.Ordinal) &&
                (DateTime.UtcNow - cached.PinnedAtUtc).TotalMinutes < 20)
            {
                try
                {
                    (m3u8Content, playlistUri) = await trace.FetchAsync(upstream, existingPin, masterUri, ctx.RequestAborted);
                    if (m3u8Content.Contains("#EXTM3U", StringComparison.Ordinal) &&
                        !m3u8Content.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
                    {
                        pinnedChildUri = existingPin;
                        pinnedAtUtc = cached.PinnedAtUtc;
                        usedPinned = true;
                    }
                }
                catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    // 回退主调度清单前重置本次追踪，保留干净的故障上下文。
                    trace = new HuyaPlaylistDiagnostics();
                    trace.LockAcquired();
                    trace.SetLine(selected?.CdnType);
                }
            }

            if (!usedPinned)
            {
                while (true)
                {
                    (m3u8Content, playlistUri) = await trace.FetchAsync(upstream, masterUri, null, ctx.RequestAborted);
                    if (!m3u8Content.Contains("#EXT-X-STREAM-INF")) break;
                    string? subPlaylistReference = FindFirstHlsVariantReference(m3u8Content);
                    if (string.IsNullOrWhiteSpace(subPlaylistReference) ||
                        !TryResolveHttpUri(playlistUri, subPlaylistReference, out var subPlaylistUri))
                    {
                        return HuyaProxyFailure(channelId, trace, invalidPlaylist: true);
                    }

                    try
                    {
                        (m3u8Content, playlistUri) = await trace.FetchAsync(
                            upstream, subPlaylistUri!, playlistUri, ctx.RequestAborted);
                        pinnedChildUri = subPlaylistUri;
                        pinnedAtUtc = DateTime.UtcNow;
                        break;
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        // A Huya master may still be live after its selected variant URL disappears.
                        if (ctx.RequestAborted.IsCancellationRequested || !trace.TryRetryMissingVariant(cached?.FetchedAt, upstream.Timeout))
                            throw;
                    }
                }
            }

            if (!m3u8Content.Contains("#EXTM3U", StringComparison.Ordinal))
            {
                return HuyaProxyFailure(channelId, trace, invalidPlaylist: true);
            }

            var currentSnapshot = HlsPlaylistContinuity.Parse(m3u8Content, playlistUri);
            HlsContinuityAssessment continuity = HlsPlaylistContinuity.Compare(cached?.Snapshot, currentSnapshot);
            string finalContent = RewriteHlsPlaylistUris(m3u8Content, playlistUri);
            DateTime fetchedAt = DateTime.UtcNow;
            HuyaPlaylistWindow? window = null;
            if (cached?.Snapshot?.MediaSequence != null && cached.Snapshot.SegmentIdentities.Count > 0 &&
                currentSnapshot.MediaSequence is long rawBase && currentSnapshot.SegmentIdentities.Count > 0)
            {
                window = HuyaPlaylistWindow.Select(cached, currentSnapshot, m3u8Content, fetchedAt - cached.FetchedAt);
                if (window == null)
                {
                    // A single stale or contradictory CDN response cannot replace the accepted window.
                    // Keep its original expiry. If the clock really reset, a fresh session can adopt it.
                    if (trace.HoldWindow(cached.FetchedAt, fetchedAt))
                        return Results.Content(HuyaPlaylistHistory.CachedContent(cached, fetchedAt), "application/vnd.apple.mpegurl");
                    if (!cached.RejectedWindowReported)
                    {
                        cached.RejectedWindowReported = true;
                        cached.FaultPreviousRawContent = cached.RawContent;
                        cached.FaultPreviousContent = cached.Content;
                        cached.FaultRawContent = m3u8Content;
                        cached.FaultContent = finalContent;
                        Globals.StreamManager?.ReportHuyaContinuitySignal(channelId, new HlsContinuityAssessment
                        {
                            Category = "sequence-regression", RequiresImmediateRecovery = true,
                            Detail = "no compatible Huya playlist window within the stale-cache limit"
                        });
                    }
                    return Results.StatusCode(StatusCodes.Status502BadGateway);
                }
                finalContent = window.Apply(finalContent, rawBase);
                if (window.Rebased) continuity = HlsContinuityAssessment.Continuous;
            }

            // Real gaps keep their decoder boundary and existing output-progress monitoring.
            if (continuity.RequiresDiscontinuity && !currentSnapshot.HasLeadingDiscontinuity)
                finalContent = HlsPlaylistContinuity.InsertLeadingDiscontinuity(finalContent);

            HuyaPlaylistHistory? history = null;
            int retained = 0;
            if (cached != null && window != null)
                finalContent = HuyaPlaylistHistory.Apply(cached, window.Rebased, finalContent, fetchedAt, out history, out retained);
            DateTime previousLog = cached?.LastPlaylistLogUtc ?? DateTime.MinValue;
            trace.Succeeded(previousLog, fetchedAt);
            if (window?.Rebased == true) trace.Rebased(window.ConfirmedForward, retained);
            var newCacheEntry = new M3u8CacheEntry
            {
                HuyaWindow = window,
                HuyaHistory = history,
                PinnedChildUri = pinnedChildUri,
                PinnedLineKey = pinnedChildUri != null ? selected?.Key : null,
                PinnedAtUtc = pinnedAtUtc,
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
        var now = DateTime.UtcNow;
        if (trace.UseCachedOnFailure(cached?.FetchedAt, now, invalidPlaylist))
            return Results.Content(HuyaPlaylistHistory.CachedContent(cached!, now), "application/vnd.apple.mpegurl");
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }
}
