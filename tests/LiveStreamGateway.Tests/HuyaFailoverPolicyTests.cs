namespace LiveStreamGateway.Tests;

public class HuyaFailoverPolicyTests
{
    private static readonly DateTime Start = new(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("[hls @ abc] skipping 1 segments ahead, expired from playlists", 1, true)]
    [InlineData("skipping 8 segments ahead, expired from playlists", 8, true)]
    [InlineData("skipping 2 segments ahead", 2, false)]
    [InlineData("skipping 3 segments ahead for another reason", 3, false)]
    public void ReaderDistinguishesExpiredSkipsFromOtherSkipNotifications(string line, int count, bool expired)
    {
        Assert.True(StreamingSession.TryParseSegmentSkip(line, out int actualCount, out bool actualExpired));
        Assert.Equal(count, actualCount);
        Assert.Equal(expired, actualExpired);
    }

    [Fact]
    public void ExpiredSkipEvidenceRequiresSeparateReportsWithinOneWindow()
    {
        var state = State();
        void Record(int seconds) =>
            state.RecordExpiredSegmentSkip(state.SessionId, state.Generation, At(seconds), At(seconds));
        bool Sustained(int seconds) => state.HasSustainedSegmentLoss(state.SessionId, state.Generation, At(seconds));
        Record(40);
        Record(40);
        Record(43);
        Assert.False(Sustained(43));
        Record(74); // More than 30 seconds since even the most recent skip.
        Assert.False(Sustained(74));
        Record(79);
        Assert.True(Sustained(79));
        Assert.True(Sustained(149)); // Sufficient time for a stalled output and a bounded network probe.
        Assert.False(Sustained(150));
    }

    [Fact]
    public void OldGenerationSessionAndInvalidReportTimesCannotConfirmLoss()
    {
        var state = State();
        long generation = state.BindSession("new", "tx", At(100));
        state.RecordExpiredSegmentSkip("new", generation, At(105), At(105));
        state.RecordExpiredSegmentSkip("session-1", generation, At(110), At(110));
        state.RecordExpiredSegmentSkip("new", generation - 1, At(110), At(110));
        state.RecordExpiredSegmentSkip("new", generation, At(130), At(115));
        state.RecordExpiredSegmentSkip("new", generation, At(99), At(115));
        state.RecordExpiredSegmentSkip("new", generation, At(115), At(149));
        Assert.False(state.HasSustainedSegmentLoss("new", generation, At(120)));
        state.RecordExpiredSegmentSkip("new", generation, At(110), At(110));
        Assert.True(state.HasSustainedSegmentLoss("new", generation, At(120)));
        long next = state.BindSession("another", "tx", At(121));
        Assert.False(state.HasSustainedSegmentLoss("another", next, At(121)));
        Assert.False(state.HasSustainedSegmentLoss("new", generation, At(121)));
    }

    [Fact]
    public void ARecoveredIsolatedSkipCannotBePairedWithANewIncident()
    {
        var state = State();
        state.RecordExpiredSegmentSkip("session-1", state.Generation, At(100), At(100));
        Assert.False(state.HasStalledLossOutput("session-1", state.Generation, At(116), new(22, At(116))));
        state.RecordExpiredSegmentSkip("session-1", state.Generation, At(100), At(117)); // Late duplicate.
        state.RecordExpiredSegmentSkip("session-1", state.Generation, At(122), At(122));
        Assert.False(state.HasStalledLossOutput("session-1", state.Generation, At(127), new(22, At(127))));
        state.RecordExpiredSegmentSkip("session-1", state.Generation, At(128), At(128));
        Assert.True(state.HasStalledLossOutput("session-1", state.Generation, At(128), new(22, At(128))));
    }

    [Fact]
    public void ConfirmedLossRequiresAValidStalledSequenceAndClearsAfterProgress()
    {
        var state = State();
        string session = "new";
        long generation = state.BindSession(session, "tx", At(95));
        bool Stalled(int now, long seq, int mtime) =>
            state.HasStalledLossOutput(session, generation, At(now), new HlsOutputProgress(seq, At(mtime)));
        state.RecordExpiredSegmentSkip(session, generation, At(100), At(100));
        Assert.False(Stalled(100, 10, 96)); // Baseline even while healthy.
        state.RecordExpiredSegmentSkip(session, generation, At(105), At(105));
        Assert.False(Stalled(105, 10, 105)); // Fresh rewrite did not reset last progress (96).
        Assert.True(Stalled(106, 10, 106));
        Assert.False(state.HasStalledLossOutput(session, generation, At(111), null));
        Assert.False(Stalled(111, 11, 94));  // Old session file.
        Assert.False(Stalled(111, 13, 116)); // Future sample.
        Assert.False(Stalled(111, 9, 111));  // Regressed sequence.
        Assert.True(Stalled(111, 10, 111));  // Invalid reads did not change the baseline.
        Assert.False(Stalled(112, 11, 112)); // One new segment: abandon a switch now.
        Assert.False(Stalled(120, 12, 120)); // 15 s of progress beyond the confirmed skips.
        Assert.False(Stalled(135, 12, 135)); // A later stall needs new evidence.
        Assert.False(state.HasSustainedSegmentLoss(session, generation, At(135)));
    }

    [Fact]
    public void OneFragmentWithSeveralReports_DoesNotQualifyForProbe()
    {
        var state = State();
        Assert.True(Failure(state, "fragment-10", 100));
        Assert.False(Failure(state, "fragment-10", 101));
        Assert.False(Failure(state, "fragment-10", 102));
        Assert.Equal(1, state.RecentDistinctFailureCount(At(102)));
        Assert.Equal(At(102), state.LastTransportFailureAt);
        Assert.False(state.CanProbe("session-1", state.Generation, At(102), false));
    }

    [Fact]
    public void TwoDistinctRecentFragments_QualifyForProbe()
    {
        var state = State();
        Failure(state, "fragment-10", 100);
        Failure(state, "fragment-11", 102);
        Assert.True(state.CanProbe("session-1", state.Generation, At(102), false));
    }

    [Fact]
    public void DistinctFailedOpensWithAnUnchangedTailRemainEvidenceAcrossRecoveryCooldown()
    {
        var state = State();
        HlsOutputProgress Tail(long sequence, int written) => new(sequence, At(written));
        bool Stalled(int now, long seq, int written) =>
            state.HasStalledLossOutput(state.SessionId, state.Generation, At(now), Tail(seq, written));
        Assert.False(Stalled(98, 50, 98));
        Failure(state, "segment-51", 100);
        Failure(state, "segment-51", 101);
        Failure(state, null, 102);
        Assert.False(Stalled(113, 50, 111));
        Failure(state, "segment-52", 115);
        Assert.True(Stalled(115, 50, 114));
        Assert.True(Stalled(220, 50, 219)); // Still the same media across the 90s recovery cooldown.
        Assert.False(Stalled(222, 51, 222));
        Assert.False(Stalled(250, 51, 248)); // A later unrelated stall needs new failures.
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void UnidentifiedReadErrorCannotConfirmASecondFailedFragment(string? secondIdentity)
    {
        var state = State();
        Failure(state, "segment-51", 100);
        Failure(state, secondIdentity, 115);
        Assert.False(state.HasStalledLossOutput(state.SessionId, state.Generation, At(119), new(50, At(98))));
    }

    [Fact]
    public void ContinuousUnknownFragmentWarnings_FormOneBurstAcrossTimeBoundaries()
    {
        var state = State();
        Assert.True(Failure(state, null, 100));
        Assert.False(Failure(state, null, 109));
        Assert.False(Failure(state, null, 118));
        Assert.False(Failure(state, null, 127));
        Assert.Equal(1, state.RecentDistinctFailureCount(At(127)));
        Assert.False(state.CanProbe("session-1", state.Generation, At(127), false));
        Assert.True(state.CanProbe("session-1", state.Generation, At(127), true));
    }

    [Fact]
    public void UnknownWarningsWithSilenceBetweenThem_FormIndependentBursts()
    {
        var state = State();
        Failure(state, null, 100);
        Failure(state, null, 111);
        Assert.Equal(2, state.RecentDistinctFailureCount(At(111)));
        Assert.True(state.CanProbe("session-1", state.Generation, At(111), false));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 10)]
    [InlineData(false, 10)]
    public void NearbyAnonymousAndIdentifiedReports_CountAsOneFailureInEitherOrder(bool anonymousFirst, int gap)
    {
        var state = State();
        Assert.True(Failure(state, anonymousFirst ? null : "fragment-10", 100));
        Assert.False(Failure(state, anonymousFirst ? "fragment-10" : null, 100 + gap));
        Assert.Equal(1, state.RecentDistinctFailureCount(At(100 + gap)));
        Assert.False(state.CanProbe("session-1", state.Generation, At(100 + gap), false));
        Assert.Equal(At(100 + gap), state.LastTransportFailureAt);
    }

    [Fact]
    public void AnonymousBurstUpgradedToKnownIdentity_RemainsOneForLaterAnonymousWarnings()
    {
        var state = State();
        Assert.True(Failure(state, null, 100));
        Assert.False(Failure(state, "fragment-10", 105));
        Assert.False(Failure(state, null, 114));
        Assert.False(Failure(state, null, 123));
        Assert.False(Failure(state, "fragment-10", 124));
        Assert.Equal(1, state.RecentDistinctFailureCount(At(124)));
        Assert.False(state.CanProbe("session-1", state.Generation, At(124), false));
    }

    [Fact]
    public void AnonymousWarningsBetweenDifferentKnownFragments_DoNotHideSecondKnownFragment()
    {
        var state = State();
        Assert.True(Failure(state, "fragment-10", 100));
        Assert.False(Failure(state, null, 101));
        Assert.True(Failure(state, "fragment-11", 102));
        Assert.False(Failure(state, null, 103));
        Assert.Equal(2, state.RecentDistinctFailureCount(At(103)));
        Assert.True(state.CanProbe("session-1", state.Generation, At(103), false));
    }

    [Fact]
    public void AnonymousFirstThenTwoDifferentKnownFragments_StillCountsTwoKnownFragments()
    {
        var state = State();
        Failure(state, null, 100);
        Assert.False(Failure(state, "fragment-10", 101));
        Assert.True(Failure(state, "fragment-11", 102));
        Assert.Equal(2, state.RecentDistinctFailureCount(At(102)));
    }

    [Fact]
    public void UpgradingAnonymousBurst_DoesNotExtendOriginalEvidenceLifetime()
    {
        var state = State();
        Failure(state, null, 100);
        Failure(state, null, 109);
        Failure(state, null, 118);
        Assert.False(Failure(state, "fragment-10", 127));
        Assert.Equal(1, state.RecentDistinctFailureCount(At(127)));
        Assert.Equal(0, state.RecentDistinctFailureCount(At(131)));
    }

    [Fact]
    public void LateKnownDuplicate_CanCollapseAnAnonymousBurstWithoutAddingEvidence()
    {
        var state = State();
        Failure(state, "fragment-10", 100);
        Failure(state, null, 115);
        Assert.Equal(2, state.RecentDistinctFailureCount(At(115)));
        Assert.False(Failure(state, "fragment-10", 116));
        Assert.Equal(1, state.RecentDistinctFailureCount(At(116)));
    }

    [Fact]
    public void OutOfOrderNearbyTimestampedReports_StillMergeConservatively()
    {
        var state = State();
        state.RecordTransportFailure("session-1", state.Generation, "fragment-10", At(109), At(110));
        Assert.False(state.RecordTransportFailure("session-1", state.Generation, null, At(100), At(110)));
        Assert.Equal(1, state.RecentDistinctFailureCount(At(110)));
    }

    [Fact]
    public void ExpiredEvidence_CannotTriggerLateProbeButStaleOutputCan()
    {
        var state = State();
        Failure(state, "a", 100);
        Failure(state, "b", 101);
        Assert.False(state.CanProbe("session-1", state.Generation, At(132), false));
        Assert.Equal(0, state.RecentDistinctFailureCount(At(132)));
        Assert.True(state.CanProbe("session-1", state.Generation, At(132), true));
    }

    [Fact]
    public void OldSessionOldGenerationFutureAndStaleSignals_AreRejected()
    {
        var state = State();
        Assert.False(state.RecordTransportFailure("old-session", state.Generation, "a", At(100), At(100)));
        Assert.False(state.RecordTransportFailure("session-1", state.Generation - 1, "a", At(100), At(100)));
        Assert.False(state.RecordTransportFailure("session-1", state.Generation, "a", At(101), At(100)));
        Assert.False(state.RecordTransportFailure("session-1", state.Generation, "a", At(69), At(100)));
        Assert.Equal(0, state.RecentDistinctFailureCount(At(100)));
        Assert.Null(state.LastTransportFailureAt);
    }

    [Fact]
    public void SignalsBeforeSessionCreation_AreRejected()
    {
        var state = new HuyaChannelLineState("source");
        var generation = state.BindSession("session-1", "tx", At(100));
        Assert.False(state.RecordTransportFailure("session-1", generation, "a", At(99), At(101)));
    }

    [Fact]
    public void InitialDwellAndProbeCooldown_HaveExactBoundaries()
    {
        var state = State();
        Assert.False(state.CanProbe("session-1", state.Generation, At(89), true));
        Assert.True(state.CanProbe("session-1", state.Generation, At(90), true));
        state.MarkProbeStarted(At(90));
        Assert.False(state.CanProbe("session-1", state.Generation, At(119), true));
        Assert.True(state.CanProbe("session-1", state.Generation, At(120), true));
    }

    [Fact]
    public void TimeoutExitRecognizedDuringRecoveryCooldown_CanProbeOnceWhenBudgetReopens()
    {
        var state = State();
        var budget = new AutomaticRecoveryBudget();
        Assert.True(budget.TryAcquire("previous", At(100), out _));
        state.BindSession("restarted", "tx", At(100));

        var exit = At(120);
        Assert.True(state.CanProbeTimeoutExit(exit, At(125)));
        Assert.False(budget.TryAcquire("restarted", At(125), out var retry));
        Assert.Equal(At(190), retry);
        Assert.True(state.CanProbeTimeoutExit(exit, retry));
        Assert.True(state.CanProbe("restarted", state.Generation, retry, true, continuingProbe: true));
        state.MarkProbeStarted(retry, afterTimeoutExit: true);
        Assert.False(state.CanProbeTimeoutExit(exit, retry));
        Assert.Equal(At(100), budget.LastActionAtUtc);
    }

    [Fact]
    public void TimeoutExitFirstObservation_RequiresCurrentSessionAndRecentExit()
    {
        var state = State();
        Assert.False(state.CanProbeTimeoutExit(At(100), At(99)));
        Assert.False(state.CanProbeTimeoutExit(At(100), At(131)));
        Assert.False(state.CanProbeTimeoutExit(At(100), At(160)));
        Assert.True(state.CanProbeTimeoutExit(At(180), At(210)));

        state.BindSession("new", "tx", At(220));
        Assert.False(state.CanProbeTimeoutExit(At(180), At(221)));
        Assert.False(state.CanProbeTimeoutExit(At(221), At(252)));
        Assert.True(state.CanProbeTimeoutExit(At(270), At(271)));
        state.MarkProbeStarted(At(271), afterTimeoutExit: true);
        Assert.False(state.CanProbeTimeoutExit(At(270), At(272)));

        state.ResetSource("other");
        Assert.False(state.CanProbeTimeoutExit(At(270), At(272)));
        state.BindSession("other-session", "al", At(273));
        Assert.True(state.CanProbeTimeoutExit(At(275), At(276)));
    }

    [Fact]
    public void ProbeFailure_IsolatesCandidateUntilExactExpiry()
    {
        var state = State();
        state.RecordProbeFailure("al", At(100));
        Assert.True(state.IsLineIsolated("al", At(279)));
        Assert.False(state.IsLineIsolated("al", At(280)));
        Assert.False(state.IsLineIsolated("tx", At(100)));
    }

    [Fact]
    public void RepeatedProbeFailure_DoesNotShortenIsolation()
    {
        var state = State();
        state.RecordProbeFailure("al", At(100));
        state.RecordProbeFailure("al", At(110));
        state.RecordProbeFailure("al", At(90));
        Assert.True(state.IsLineIsolated("al", At(289)));
        Assert.False(state.IsLineIsolated("al", At(290)));
    }

    [Fact]
    public void AllBadBatches_BackOffExponentiallyAndRemainCapped()
    {
        var state = State();
        state.MarkAllCandidatesFailed(At(100));
        Assert.Equal(At(130), state.AllCandidatesRetryAtUtc);
        Assert.False(state.CanProbe("session-1", state.Generation, At(129), true));
        Assert.True(state.CanProbe("session-1", state.Generation, At(130), true));
        state.MarkAllCandidatesFailed(At(130));
        Assert.Equal(At(190), state.AllCandidatesRetryAtUtc);
        state.MarkAllCandidatesFailed(At(190));
        Assert.Equal(At(310), state.AllCandidatesRetryAtUtc);
        state.MarkAllCandidatesFailed(At(310));
        Assert.Equal(At(550), state.AllCandidatesRetryAtUtc);
        state.MarkAllCandidatesFailed(At(550));
        Assert.Equal(At(850), state.AllCandidatesRetryAtUtc);
        state.MarkAllCandidatesFailed(At(850));
        Assert.Equal(At(1150), state.AllCandidatesRetryAtUtc);
    }

    [Fact]
    public void Switch_RequiresCurrentIdentityNonIsolatedDifferentRouteAndDwell()
    {
        var state = State();
        long generation = state.Generation;
        state.RecordProbeFailure("hs", At(100));
        Assert.False(state.TrySelectLine("old-session", generation, "al", At(100)));
        Assert.False(state.TrySelectLine("session-1", generation - 1, "al", At(100)));
        Assert.False(state.TrySelectLine("session-1", generation, "hs", At(100)));
        Assert.False(state.TrySelectLine("session-1", generation, "tx", At(100)));
        Assert.False(state.TrySelectLine("session-1", generation, "al", At(89)));
        Assert.Equal("tx", state.SelectedLineKey);
        Assert.True(state.TrySelectLine("session-1", generation, "al", At(100)));
        Assert.Equal("al", state.SelectedLineKey);
        Assert.Equal(generation + 1, state.Generation);
        Assert.False(state.TrySelectLine("session-1", generation, "hs", At(300)));
    }

    [Fact]
    public void SuccessfulSwitch_ClearsOldEvidenceAndAllBadBackoff()
    {
        var state = State();
        Failure(state, "a", 100);
        Failure(state, "b", 101);
        state.MarkAllCandidatesFailed(At(100));
        Assert.True(state.TrySelectLine("session-1", state.Generation, "al", At(130)));
        Assert.Equal(0, state.RecentDistinctFailureCount(At(130)));
        Assert.Null(state.LastTransportFailureAt);
        Assert.Null(state.AllCandidatesRetryAtUtc);
        Assert.False(state.CanProbe("session-1", state.Generation, At(219), true));
        Assert.True(state.CanProbe("session-1", state.Generation, At(220), true));
    }

    [Fact]
    public void NewSession_PreservesRouteIsolationAndCooldownButClearsFailures()
    {
        var state = State();
        Failure(state, "a", 100);
        state.RecordProbeFailure("al", At(100));
        state.MarkProbeStarted(At(100));
        long previous = state.Generation;
        long current = state.BindSession("session-2", "tx", At(110));
        Assert.Equal(previous + 1, current);
        Assert.Equal("tx", state.SelectedLineKey);
        Assert.Equal(Start, state.SelectedAtUtc);
        Assert.True(state.IsLineIsolated("al", At(110)));
        Assert.Equal(0, state.RecentDistinctFailureCount(At(110)));
        Assert.Null(state.LastTransportFailureAt);
        Assert.False(state.CanProbe("session-2", current, At(129), true));
        Assert.True(state.CanProbe("session-2", current, At(130), true));
        Assert.False(state.IsCurrent("session-1", previous));
        Assert.Equal(current, state.BindSession("session-2", "tx", At(120)));
    }

    [Fact]
    public void SourceChange_ForgetsPreferencesAndPenaltiesButUnchangedSourceDoesNot()
    {
        var state = State();
        state.RecordProbeFailure("al", At(100));
        state.MarkProbeStarted(At(100));
        state.MarkAllCandidatesFailed(At(100));
        long previous = state.Generation;
        Assert.False(state.ResetSource("source"));
        Assert.Equal(previous, state.Generation);
        Assert.True(state.IsLineIsolated("al", At(101)));
        Assert.True(state.ResetSource("new-source"));
        Assert.Equal("new-source", state.SourceFingerprint);
        Assert.Null(state.SelectedLineKey);
        Assert.Null(state.SelectedAtUtc);
        Assert.Null(state.LastProbeAtUtc);
        Assert.Null(state.AllCandidatesRetryAtUtc);
        Assert.False(state.IsLineIsolated("al", At(101)));
        Assert.False(state.IsCurrent("session-1", previous));
    }

    [Fact]
    public void SharedRecoveryBudget_EnforcesCooldownAcrossAllCauseTypes()
    {
        var budget = new AutomaticRecoveryBudget();
        Assert.True(budget.TryAcquire("media-session", Start, out var first));
        Assert.Equal(Start, first);
        Assert.False(budget.TryAcquire("manifest-session", At(89), out var retry));
        Assert.Equal(At(90), retry);
        Assert.True(budget.TryAcquire("exit-session", At(90), out _));
        Assert.Equal(At(180), budget.GetRetryAt("route-switch-session", At(91)));
    }

    [Fact]
    public void SharedRecoveryBudget_AllowsAtMostThreeActionsInRollingTenMinutes()
    {
        var budget = new AutomaticRecoveryBudget();
        Assert.True(budget.TryAcquire("s1", Start, out _));
        Assert.True(budget.TryAcquire("s2", At(90), out _));
        Assert.True(budget.TryAcquire("s3", At(180), out _));
        Assert.False(budget.TryAcquire("s4", At(270), out var retry));
        Assert.Equal(At(600), retry);
        Assert.False(budget.TryAcquire("s4", At(599), out _));
        Assert.True(budget.TryAcquire("s4", At(600), out _));
        Assert.Equal(At(690), budget.GetRetryAt("s5", At(600)));
    }

    [Fact]
    public void SameSession_CannotSpendBudgetTwiceEvenAfterWindowExpires()
    {
        var budget = new AutomaticRecoveryBudget();
        Assert.True(budget.TryAcquire("same-session", Start, out _));
        Assert.Equal(DateTime.MaxValue, budget.GetRetryAt("same-session", At(3600)));
        Assert.False(budget.TryAcquire("same-session", At(3600), out var retry));
        Assert.Equal(DateTime.MaxValue, retry);
        Assert.True(budget.TryAcquire("new-session", At(3600), out _));
    }

    [Fact]
    public void BudgetAvailabilityChecksAndRejectedAcquisition_DoNotConsumeActions()
    {
        var budget = new AutomaticRecoveryBudget();
        Assert.Equal(Start, budget.GetRetryAt("s1", Start));
        Assert.Equal(Start, budget.GetRetryAt("s1", Start));
        Assert.Null(budget.LastActionAtUtc);
        Assert.True(budget.TryAcquire("s1", Start, out _));
        Assert.False(budget.TryAcquire("s2", At(1), out _));
        Assert.Equal(Start, budget.LastActionAtUtc);
        Assert.True(budget.TryAcquire("s2", At(90), out _));
    }

    private static HuyaChannelLineState State()
    {
        var state = new HuyaChannelLineState("source");
        state.BindSession("session-1", "tx", Start);
        return state;
    }

    private static bool Failure(HuyaChannelLineState state, string? identity, int seconds) =>
        state.RecordTransportFailure(state.SessionId, state.Generation, identity, At(seconds), At(seconds));

    private static DateTime At(int seconds) => Start.AddSeconds(seconds);
}
