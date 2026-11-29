namespace LiveStreamGateway.Tests;

public class HuyaPlaylistExitEvidenceTests
{
    private static readonly DateTime Baseline = new(2026, 11, 28, 14, 19, 12, DateTimeKind.Utc);
    private const string ReadTimeout = "[http @ 000002340000] Error reading HTTP response: ";
    private const string Hls = "[in#0/hls @ 000002341111] ";
    private const string Reload = Hls + "Failed to reload playlist 0";
    private const string Expired = Hls + "skipping 7 segments ahead, expired from playlists";
    private const string Demux = Hls + "Error during demuxing: ";
    private const string WindowsTimeout = "Error number -138 occurred";

    [Theory]
    [InlineData(WindowsTimeout)]
    [InlineData("Error number -110 occurred")]
    [InlineData("Connection timed out")]
    [InlineData("Operation timed out")]
    public void MaxixiTerminalSequenceSurvivesPipeDrainAfterExit(string timeout)
    {
        var evidence = new HuyaPlaylistExitEvidence();
        var exit = Baseline.AddSeconds(1);
        evidence.Observe(ReadTimeout + timeout, Baseline);
        evidence.Observe(Reload, Baseline);
        evidence.Observe(Expired, exit);
        evidence.Observe(Demux + timeout, exit.AddMilliseconds(500));
        Assert.True(evidence.MatchesExit(exit, exitCode: 0));
        Assert.True(evidence.MatchesExit(exit, exitCode: 1));
        Assert.False(evidence.MatchesExit(exit.AddMinutes(1), exitCode: 1));
    }

    [Theory]
    [InlineData(Hls + "Failed to open segment 123 of playlist 0")]
    [InlineData(Hls + "Error when loading first segment")]
    [InlineData(ReadTimeout + "Connection reset by peer")]
    public void DifferentHttpFailureDoesNotMatchPlaylistReload(string intervening)
    {
        var evidence = new HuyaPlaylistExitEvidence();
        evidence.Observe(ReadTimeout + WindowsTimeout, Baseline);
        evidence.Observe(intervening, Baseline);
        evidence.Observe(Reload, Baseline);
        evidence.Observe(Expired, Baseline);
        Assert.False(evidence.MatchesExit(Baseline, exitCode: 1));
    }

    [Theory]
    [InlineData("Error number -1380 occurred")]
    [InlineData("HTTP error 403 Forbidden")]
    [InlineData("bad address: https://example.invalid/Connection timed out")]
    public void OtherFailuresDoNotBecomeTimeouts(string text)
    {
        var evidence = new HuyaPlaylistExitEvidence();
        evidence.Observe(ReadTimeout + text, Baseline);
        evidence.Observe(Reload, Baseline);
        evidence.Observe(Expired, Baseline);
        Assert.False(evidence.MatchesExit(Baseline, 1));
    }

    [Fact]
    public void EarlierLossOrDifferentTerminalErrorDoesNotExplainExit()
    {
        var evidence = new HuyaPlaylistExitEvidence();
        evidence.Observe(Expired, Baseline.AddSeconds(-35));
        evidence.Observe(ReadTimeout + WindowsTimeout, Baseline);
        evidence.Observe(Reload, Baseline);
        Assert.False(evidence.MatchesExit(Baseline, exitCode: 1));
        evidence.Observe(Expired, Baseline);
        Assert.False(evidence.MatchesExit(Baseline, exitCode: 0));
        evidence.Observe(Demux + "Input/output error", Baseline);
        Assert.False(evidence.MatchesExit(Baseline, exitCode: 1));
    }

    [Theory]
    [InlineData("[out#0/hls @ abc] Error writing trailer: No space left on device")]
    [InlineData("[out#0/hls @ abc] Error closing file: Disk quota exceeded")]
    [InlineData("[aost#0:1/copy @ abc] Error submitting a packet to the muxer: Permission denied")]
    [InlineData("[vost#0:0/copy @ abc] Error submitting a packet to the muxer: Read-only file system")]
    [InlineData("av_interleaved_write_frame(): Input/output error")]
    [InlineData("av_interleaved_write_frame: No space left on device")]
    public void RecentLocalOutputFailureVetoesPlaylistTimeoutExit(string outputError)
    {
        var evidence = new HuyaPlaylistExitEvidence();
        evidence.Observe(outputError, Baseline.AddSeconds(-31));
        evidence.Observe(ReadTimeout + WindowsTimeout, Baseline);
        evidence.Observe(Reload, Baseline);
        evidence.Observe(Expired, Baseline);
        Assert.True(evidence.MatchesExit(Baseline, exitCode: 1));
        evidence.Observe(outputError, Baseline);
        evidence.Observe(Demux + WindowsTimeout, Baseline);
        Assert.False(evidence.MatchesExit(Baseline, exitCode: 1));
    }

    [Theory]
    [InlineData("[out#0/hls @ abc] video:16000KiB audio:512KiB muxing overhead: unknown")]
    [InlineData("[out#0/hls @ abc] Error muxing a packet")]
    [InlineData("[out#0/hls @ abc] Error closing file: End of file")]
    [InlineData("[aost#0:1/copy @ abc] Error submitting a packet to the muxer: Immediate exit requested")]
    [InlineData("av_interleaved_write_frame(): End of file")]
    [InlineData("[in#0/hls @ abc] Error writing trailer: No space left on device")]
    [InlineData("[http @ abc] Opening 'https://example.invalid/av_interleaved_write_frame: No space left on device'")]
    public void TeardownAndUnrelatedMessagesPreservePlaylistTimeoutClassification(string line)
    {
        var evidence = new HuyaPlaylistExitEvidence();
        evidence.Observe(ReadTimeout + WindowsTimeout, Baseline);
        evidence.Observe(Reload, Baseline);
        evidence.Observe(Expired, Baseline);
        evidence.Observe(Demux + WindowsTimeout, Baseline);
        evidence.Observe(line, Baseline);
        Assert.True(evidence.MatchesExit(Baseline, exitCode: 0));
    }

    [Fact]
    public void TimeoutAndReloadMustBeAdjacentInTimeAndFromTheSameInput()
    {
        var evidence = new HuyaPlaylistExitEvidence();
        evidence.Observe(ReadTimeout + WindowsTimeout, Baseline.AddSeconds(-8));
        evidence.Observe(Reload, Baseline);
        evidence.Observe(Expired, Baseline);
        Assert.False(evidence.MatchesExit(Baseline, 1));

        evidence.Observe(ReadTimeout + WindowsTimeout, Baseline);
        evidence.Observe("[in#1/hls @ 00001234] Failed to reload playlist 0", Baseline);
        Assert.False(evidence.MatchesExit(Baseline, 1));
    }
}
