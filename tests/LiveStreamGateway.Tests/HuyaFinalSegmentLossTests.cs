using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

public sealed partial class HuyaRecoveryIntegrationTests
{
    [Fact]
    public void FinalSegmentEvidenceRequiresFourDistinctTimedLossesInOneSession()
    {
        var state = new HuyaChannelLineState("fingerprint");
        long generation = state.BindSession("session", "TX", Clock.AddMinutes(-5));
        void Add(string id, double seconds) => state.RecordFinalSegmentLoss("session", generation, id, Clock.AddSeconds(seconds), Clock);
        Add("1", -61);
        Add("2", -11); Add("3", -8); Add("4", -5);
        Add("4", -1); Add("", -1);
        state.RecordFinalSegmentLoss("old", generation, "5", Clock.AddSeconds(-1), Clock);
        state.RecordFinalSegmentLoss("session", generation-1, "5", Clock.AddSeconds(-1), Clock);
        Add("5", 1);
        Assert.False(state.HasSustainedFinalLoss("session", generation, Clock));
        Add("5", -1);
        Assert.True(state.HasSustainedFinalLoss("session", generation, Clock));
        Assert.True(state.HasSustainedFinalLoss("session", generation, Clock.AddSeconds(14)));
        Add("5", 0); // Same final stderr line cannot renew the incident.
        Assert.False(state.HasSustainedFinalLoss("session", generation, Clock.AddSeconds(15)));
        long next = state.BindSession("replacement", "TX", Clock);
        Assert.False(state.HasSustainedFinalLoss("replacement", next, Clock));
        foreach (int n in Enumerable.Range(1,4))
            state.RecordFinalSegmentLoss("replacement", next, n.ToString(), Clock.AddSeconds(n), Clock.AddSeconds(4));
        Assert.False(state.HasSustainedFinalLoss("replacement", next, Clock.AddSeconds(4)));
    }

    [Theory]
    [InlineData(true, 4, 2, true)]
    [InlineData(false, 4, 2, false)]
    [InlineData(true, 3, 2, false)]
    [InlineData(true, 4, 1, false)]
    public async Task FinalSkipsSwitchEvenWhileOutputAdvancesOnlyToVerifiedBackup(
        bool retry, int distinct, int backupSamples, bool expectedSwitch)
    {
        var token = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        DateTime now = DateTime.UtcNow;
        WriteManifest(scope, 120, now.AddSeconds(-1));
        var parser = new MediaTransportFaultParser(retry);
        foreach (int seq in Enumerable.Range(1,distinct))
        {
            string open = $"Failed to open segment {seq} of playlist 0";
            string abandoned = $"Segment {seq} of playlist 0 failed too many times, skipping";
            foreach (string line in new[]{open, abandoned, abandoned, "Error when loading first segment"})
            {
                if (parser.Parse(line) is not { } parsed) continue;
                PrivateMethod("RecordHuyaTransportFailure").Invoke(scope.Service, [new MediaFaultSignal(
                    scope.Channel.Id, fixture.Session.SessionId, 1, now.AddSeconds(-32 + 6*seq),
                    MediaFaultKind.TransportFailure, parsed.Category, "", false,
                    SegmentIdentity: parsed.SegmentIdentity, RouteGeneration: fixture.Generation,
                    FinalSegmentLoss: parsed.FinalSegmentLoss)]);
            }
        }
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        var results = SuccessfulAlternativeResults(fixture.Candidates, "UnsafePlaylistUri");
        results[1] = results[1] with { SampleCount = backupSamples };
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates, results, extractor, cancellation);
        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);
        Assert.Equal(fixture.Candidates[expectedSwitch ? 1 : 0].Key, fixture.State.SelectedLineKey);
        Assert.Equal(expectedSwitch ? 1 : 0, BudgetActionCount(scope.Budget));
        Assert.Equal(expectedSwitch, fixture.State.IsLineIsolated(fixture.Candidates[0].Key, DateTime.UtcNow));
    }
}
