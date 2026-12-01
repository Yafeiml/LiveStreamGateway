using LiveStreamGateway;

internal static class HuyaProbeDecisionPolicy
{
    // Unsupported routing/container modes mean "cannot verify", not proof that a working
    // production route is unhealthy. Do not switch away just because a probe is stricter.
    internal static bool IsQualityFailure(HuyaLineProbeResult result) => !result.Success &&
        result.Category is "HttpStatus" or "LengthMismatch" or "InvalidTransportStream" or
            "Timeout" or "TransportError" or "SlowDownload" or "PlaylistNotAdvancing" or "InvalidPlaylist";

    internal static HuyaLineProbeResult? SelectAlternative(string currentLineKey,
        IReadOnlyList<HuyaLineProbeResult> results, bool faultStillPresent,
        IReadOnlySet<string> isolatedLines, bool stalledSegmentLoss = false)
    {
        var current = results.FirstOrDefault(item => item.LineKey == currentLineKey);
        if (current == null || !(stalledSegmentLoss || (faultStillPresent && IsQualityFailure(current)))) return null;
        return SelectVerifiedBackup(currentLineKey, results, isolatedLines);
    }

    internal static HuyaLineProbeResult? SelectVerifiedBackup(string currentLineKey,
        IReadOnlyList<HuyaLineProbeResult> results, IReadOnlySet<string> isolatedLines) =>
        results.Where(item => item.LineKey != currentLineKey && IsVerifiedBackup(item) &&
                !isolatedLines.Contains(item.LineKey))
            .OrderBy(item => item.DownloadMediaRatio).FirstOrDefault();

    internal static bool IsVerifiedBackup(HuyaLineProbeResult result) =>
        result.Success && result.SampleCount >= 2 && double.IsFinite(result.DownloadMediaRatio) &&
        result.DownloadMediaRatio is >= 0 and <= 0.65;

    internal static bool CanEndProbe(HuyaLineProbeResult result, bool isCurrent, bool stalledLoss) =>
        isCurrent ? result.Success && !stalledLoss : IsVerifiedBackup(result);
}
