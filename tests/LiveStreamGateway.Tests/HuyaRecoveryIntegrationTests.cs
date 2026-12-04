using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

[Collection("StreamManager shutdown globals")]
public sealed partial class HuyaRecoveryIntegrationTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly DateTime Clock = new(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task IdleCheckSkipsBusyStartupGateWithoutHoldingUpOtherChannels()
    {
        await using var scope = new RecoveryTestScope();
        scope.Channel.AutoSleep = true;
        var session = scope.InstallSentinelSession("viewer", DateTime.UtcNow);
        var gate = PrivateDictionary<SemaphoreSlim>(scope.Service, "_startupLocks")
            .GetOrAdd(scope.Channel.Id, _ => new(1, 1));
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        Task stop;
        try
        {
            stop = (Task)PrivateMethod("StopIdlePlaybackAsync").Invoke(scope.Service,
                [scope.Channel.Id, 60, TestContext.Current.CancellationToken])!;
            Assert.True(stop.IsCompletedSuccessfully);
            Globals.LastClientAccessTime[scope.Channel.Id] = DateTime.UtcNow;
        }
        finally { gate.Release(); }
        await stop.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.Same(session, GetSessions(scope.Service)[scope.Channel.Id]);
    }

    private static async Task WaitForVerdictAsync(ChannelStatus status, ChannelState expected, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TestTimeout);
        while (Globals.GetState(status.Id) != expected) await Task.Delay(10, limit.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepingChannelReturnsWakingWhileOneSharedLookupIsBlocked(bool globalOnDemand)
    {
        await using var scope = new RecoveryTestScope();
        if (globalOnDemand) scope.EnableOnDemandWithActiveViewer();
        else scope.Channel.AutoSleep = true;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        var token = TestContext.Current.CancellationToken;
        var viewers = Enumerable.Range(0, 8)
            .Select(_ => scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token)).ToArray();
        var manifests = await Task.WhenAll(viewers).WaitAsync(TestTimeout, token);
        Assert.All(manifests, m => Assert.Contains("waking-", m));
        await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
        Assert.Equal(1, scope.Extractor.LookupCount);
        scope.Extractor.ReportOffline();
        await WaitForVerdictAsync(scope.Status, ChannelState.Offline, token);
        var next = await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
        Assert.DoesNotContain("#EXT-X-ENDLIST", next);
        Assert.Empty(GetSessions(scope.Service));
        Assert.Equal(1, scope.Extractor.LookupCount);
    }

    [Theory]
    [InlineData(ChannelState.Offline)]
    [InlineData(ChannelState.Ended)]
    [InlineData(ChannelState.Error)]
    public async Task SleepingOpenUsesFirstSourceVerdictDuringGrace(ChannelState verdict)
    {
        await using var scope = new RecoveryTestScope();
        scope.Channel.AutoSleep = true;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        var token = TestContext.Current.CancellationToken;
        var open = scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
        await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
        if (verdict == ChannelState.Offline) scope.Extractor.ReportOffline();
        else if (verdict == ChannelState.Ended) scope.Extractor.ReportEnded();
        else scope.Extractor.ReportAuthenticationError();

        var playlist = await open.WaitAsync(TestTimeout, token);
        Assert.Equal(verdict, Globals.GetState(scope.Channel.Id));
        if (verdict == ChannelState.Offline)
        {
            Assert.Contains("waiting-", playlist);
            Assert.DoesNotContain("waking-", playlist);
        }
        else Assert.Null(playlist); // Existing HTTP 503 contract for a fresh Ended/Error tune.
        Assert.Equal(1, scope.Extractor.LookupCount);
    }

    [Fact]
    public async Task CancellingTheFirstViewerLeavesTheSharedWakeAvailableImmediately()
    {
        await using var scope = new RecoveryTestScope();
        scope.Channel.AutoSleep = true;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        var token = TestContext.Current.CancellationToken;
        using var firstClient = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, firstClient.Token);
        try
        {
            await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
            firstClient.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            var next = scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
            Assert.True(next.IsCompletedSuccessfully);
            Assert.Contains("waking-", await next);
            Assert.Equal(1, scope.Extractor.LookupCount);
        }
        finally { scope.Extractor.ReportOffline(); }
    }

    [Fact]
    public async Task DisablingAChannelDuringFirstWakeReturnsNoPlaylist()
    {
        await using var scope = new RecoveryTestScope();
        scope.Channel.AutoSleep = true;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        var token = TestContext.Current.CancellationToken;
        var open = scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
        try
        {
            await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
            lock (Globals.ConfigLock) scope.Channel.Enable = false;
            Assert.Null(await open.WaitAsync(TestTimeout, token));
        }
        finally { scope.Extractor.ReportOffline(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SleepingOpenUsesTheFirstPublishedSegmentBeforeOrAfterGrace(bool fast)
    {
        await using var scope = new RecoveryTestScope();
        scope.Channel.AutoSleep = true;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        var token = TestContext.Current.CancellationToken;
        var elapsed = Stopwatch.StartNew();
        var open = scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
        try
        {
            await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
            if (!fast)
            {
                var waking = await open.WaitAsync(TimeSpan.FromSeconds(3), token);
                Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(1.7));
                Assert.Equal(2, waking!.Split('\n').Count(line => line.Contains("waking-")));
            }

            // Publish one complete, locally generated TS, as if it had just arrived from FFmpeg.
            using var huya = new DisposableHuyaExtractor();
            var live = InstallRunningHuyaSession(scope, huya, sessionId: Guid.NewGuid().ToString("N"));
            string name = Assert.Single(PublishPlayableSegments(scope.ChannelDirectory, live.Session.SessionId, 1));

            var manifest = fast ? await open.WaitAsync(TestTimeout, token) :
                await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
            Assert.NotNull(manifest);
            Assert.Contains(name, manifest);
            Assert.Equal(fast ? 0 : 2, manifest.Split('\n').Count(line => line.Contains("waking-")));
            Assert.Equal(1, scope.Extractor.LookupCount);
        }
        finally { scope.Extractor.ReportOffline(); }
    }

    [Fact]
    public async Task AlreadyStreamingDemandChannelKeepsItsFullNativeWindowOnFirstTune()
    {
        await using var scope = new RecoveryTestScope();
        scope.Channel.AutoSleep = true;
        using var huya = new DisposableHuyaExtractor();
        var live = InstallRunningHuyaSession(scope, huya, sessionId: Guid.NewGuid().ToString("N"));
        string[] names = PublishPlayableSegments(scope.ChannelDirectory, live.Session.SessionId, 3);
        Globals.UpdateState(scope.Channel.Id, ChannelState.Streaming);
        var manifest = await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, TestContext.Current.CancellationToken);
        Assert.NotNull(manifest);
        Assert.All(names, file => Assert.Contains(file, manifest));
        Assert.DoesNotContain("waking-", manifest);
        Assert.Equal(0, scope.Extractor.LookupCount);
    }

    private static string[] PublishPlayableSegments(string directory, string sessionId, int count)
    {
        var names = Enumerable.Range(0, count).Select(i => $"segment_{sessionId}_{i:D10}.ts").ToArray();
        for (int i = 0; i < names.Length; i++)
            File.WriteAllBytes(Path.Combine(directory, names[i]), RetryMedia.GetSegment(i));
        File.WriteAllText(Path.Combine(directory, "stream.m3u8"), "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n" +
            string.Concat(names.Select(file => $"#EXTINF:3.413333,\n{file}\n")));
        return names;
    }

    [Fact]
    public async Task AlwaysOnFirstViewersShareOneLookupAndReceiveTheConfirmedOfflineStream()
    {
        await using var scope = new RecoveryTestScope();
        var token = TestContext.Current.CancellationToken;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Checking);
        var first = scope.Service.OpenPlaybackAsync(scope.Channel.Id, false, token);
        await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
        var second = scope.Service.OpenPlaybackAsync(scope.Channel.Id, false, token);
        scope.Extractor.ReportOffline();
        foreach (var manifest in await Task.WhenAll(first, second).WaitAsync(TestTimeout, token))
        {
            Assert.Contains("waiting-", manifest);
            Assert.DoesNotContain("waking-", manifest);
        }
        Assert.Equal(1, scope.Extractor.LookupCount);
        Assert.Empty(GetSessions(scope.Service));
    }

    [Fact]
    public async Task AbandonedWakeSleepsEarlyAndPreservesAuthenticationBackoff()
    {
        await using var scope = new RecoveryTestScope();
        var token = TestContext.Current.CancellationToken;
        scope.Channel.AutoSleep = true;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        Assert.Contains("waking-", await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token, wakeGraceMilliseconds: 50));
        // Player discovery may open the manifest twice before committing to this channel.
        Assert.Contains("waking-", await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token));
        await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
        scope.Extractor.ReportAuthenticationError();
        await WaitForVerdictAsync(scope.Status, ChannelState.Error, token);
        Globals.LastClientAccessTime[scope.Channel.Id] = DateTime.UtcNow.AddSeconds(-55);
        await ((Task)PrivateMethod("StopIdlePlaybackAsync").Invoke(scope.Service,
            [scope.Channel.Id, 300, token])!).WaitAsync(TestTimeout, token);
        Assert.Equal(ChannelState.Sleeping, scope.Status.State);
        Assert.Empty(GetSessions(scope.Service));
        Assert.Null(await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token));
        Assert.Equal(ChannelState.Error, scope.Status.State);
        Assert.Equal(1, scope.Extractor.LookupCount);
    }

    [Fact]
    public async Task RepeatedPlaylistReadsKeepFullIdleLease()
    {
        await using var scope = new RecoveryTestScope();
        var token = TestContext.Current.CancellationToken;
        scope.Channel.AutoSleep = true;
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
        PrivateDictionary<DateTime>(scope.Service, "_unconfirmedDemand")[scope.Channel.Id] = DateTime.UtcNow.AddSeconds(-3);
        await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true, token);
        scope.Extractor.ReportOffline();
        await WaitForVerdictAsync(scope.Status, ChannelState.Offline, token);
        Globals.LastClientAccessTime[scope.Channel.Id] = DateTime.UtcNow.AddSeconds(-55);
        async Task ReconcileIdle() => await (Task)PrivateMethod("StopIdlePlaybackAsync").Invoke(
            scope.Service, [scope.Channel.Id, 300, token])!;
        await ReconcileIdle();
        Assert.Equal(ChannelState.Offline, scope.Status.State);
        Globals.LastClientAccessTime[scope.Channel.Id] = DateTime.UtcNow.AddSeconds(-305);
        await ReconcileIdle();
        Assert.Equal(ChannelState.Sleeping, scope.Status.State);
        Assert.Equal(1, scope.Extractor.LookupCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoAudienceSkipsSourceDiscoveryAcrossSchedulerPasses(bool globalOnDemand)
    {
        await using var scope = new RecoveryTestScope();
        var token = TestContext.Current.CancellationToken;
        if (globalOnDemand)
        {
            scope.EnableOnDemandWithActiveViewer();
            Globals.LastClientAccessTime.TryRemove(scope.Channel.Id, out _);
        }
        else scope.Channel.AutoSleep = true;
        for (int i = 0; i < 3; i++)
            Assert.True(await scope.Service.HandleDemandAsync(scope.Channel, scope.Status.State, false, 300, token));
        Assert.Equal(ChannelState.Sleeping, scope.Status.State);
        Assert.Equal(0, scope.Extractor.LookupCount);
        Assert.Empty(GetSessions(scope.Service));
    }

    [Fact]
    public async Task PrewarmedChannelUsesTheFullIdleTimeoutWithoutAViewer()
    {
        await using var scope = new RecoveryTestScope();
        scope.Channel.AutoSleep = true;
        var token = TestContext.Current.CancellationToken;
        PrivateMethod("RecordDemand").Invoke(scope.Service, [scope.Channel.Id, true]);
        scope.Extractor.ReportOffline();
        Assert.True(await scope.Service.HandleDemandAsync(scope.Channel, scope.Status.State, false, 300, token));
        await WaitForVerdictAsync(scope.Status, ChannelState.Offline, token);
        Globals.LastClientAccessTime[scope.Channel.Id] = DateTime.UtcNow.AddSeconds(-60);
        await scope.Service.HandleDemandAsync(scope.Channel, scope.Status.State, false, 300, token);
        Assert.Equal(ChannelState.Offline, scope.Status.State);
        Globals.LastClientAccessTime[scope.Channel.Id] = DateTime.UtcNow.AddSeconds(-310);
        await scope.Service.HandleDemandAsync(scope.Channel, scope.Status.State, false, 300, token);
        Assert.Equal(ChannelState.Sleeping, scope.Status.State);
        Assert.Equal(1, scope.Extractor.LookupCount);
    }

    [Fact]
    public void LegacyChannelConfigurationDefaultsToAlwaysOn()
    {
        var config = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("""{"Channels":[{"Id":"old"}]}""")!;
        Assert.Equal("AlwaysOn", config.StreamingMode);
        Assert.False(Assert.Single(config.Channels).AutoSleep);
        Assert.Equal(300, config.IdleTimeoutSeconds);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("edited")]
    [InlineData("recreated")]
    [InlineData("recreated-config")]
    public async Task OldOfflineLookupCannotPublishWaitingForChangedChannel(string change)
    {
        await using var scope = new RecoveryTestScope();
        Globals.UpdateState(scope.Channel.Id, ChannelState.Checking);
        var token = TestContext.Current.CancellationToken;
        var open = scope.Service.OpenPlaybackAsync(scope.Channel.Id, false, token);
        await scope.Extractor.Entered.WaitAsync(TestTimeout, token);
        if (change == "recreated")
        {
            lock (Globals.StatusLock)
            {
                Globals.ChannelStatuses.Remove(scope.Status);
                Globals.ChannelStatuses.Add(new() { Id = scope.Channel.Id, Name = scope.Channel.Name });
            }
        }
        else
        {
            lock (Globals.ConfigLock)
            {
                // Management edits the existing configuration object in place.
                if (change == "recreated-config")
                {
                    Globals.Config.Channels.Remove(scope.Channel);
                    Globals.Config.Channels.Add(new ChannelConfig
                    {
                        Id = scope.Channel.Id, Name = scope.Channel.Name, Url = scope.Channel.Url,
                        Platform = scope.Channel.Platform, Quality = scope.Channel.Quality
                    });
                }
                else if (change == "edited") scope.Channel.Url += "/new-room";
                else scope.Channel.Enable = false;
            }
        }
        scope.Extractor.ReportOffline();
        Assert.Null(await open.WaitAsync(TestTimeout, token));
        Assert.NotEqual(ChannelState.Offline, Globals.GetState(scope.Channel.Id));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EnabledChannelCanBeTunedBeforeBackgroundStatusSync(bool onDemand, bool newlyAdded)
    {
        await using var scope = new RecoveryTestScope();
        if (newlyAdded)
        {
            lock (Globals.StatusLock) Globals.ChannelStatuses.Remove(scope.Status);
        }
        else
            Globals.UpdateState(scope.Channel.Id, ChannelState.Disabled); // enabled again before next poll
        scope.Channel.AutoSleep = onDemand;
        scope.Extractor.ReportOffline();
        string? manifest = await scope.Service.OpenPlaybackAsync(scope.Channel.Id, onDemand, TestContext.Current.CancellationToken);
        Assert.Contains("waiting-", manifest);
        await WaitForVerdictAsync(Globals.ChannelStatuses.First(s => s.Id == scope.Channel.Id), ChannelState.Offline, TestContext.Current.CancellationToken);
        Assert.Equal(1, scope.Extractor.LookupCount);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(30, 30, true)]
    [InlineData(31, 30, false)]
    [InlineData(20, 21, false)]
    [InlineData(20, -1, false)]
    [InlineData(-1, 0, false)]
    public void ProbeFreshness_RejectsExpiredFutureOrReversedResults(int nowSeconds, int completedSeconds, bool expected)
    {
        Assert.Equal(expected, StreamManagerService.IsFreshProbe(
            Clock, Clock.AddSeconds(completedSeconds), Clock.AddSeconds(nowSeconds)));
    }

    [Fact]
    public void SourceFingerprint_IsStableForPresentationChangesAndPlatformCase()
    {
        var source = Source();
        var presentation = Source();
        presentation.Id = "another-id";
        presentation.Name = "renamed";
        presentation.Enable = false;
        presentation.Platform = "HUYA";
        Assert.Equal(StreamManagerService.SourceFingerprint(source), StreamManagerService.SourceFingerprint(presentation));
    }

    [Fact]
    public void SourceFingerprint_UsesFieldBoundariesAndIncludesQualityAndCookies()
    {
        var first = Source();
        first.Url = "abc";
        first.Quality = "d";
        var second = Source();
        second.Url = "ab";
        second.Quality = "cd";
        Assert.NotEqual(StreamManagerService.SourceFingerprint(first), StreamManagerService.SourceFingerprint(second));

        second = Source();
        second.Cookies = "changed=credential";
        Assert.NotEqual(StreamManagerService.SourceFingerprint(Source()), StreamManagerService.SourceFingerprint(second));
        var changedQuality = Source();
        changedQuality.Quality = "HD";
        Assert.NotEqual(StreamManagerService.SourceFingerprint(Source()), StreamManagerService.SourceFingerprint(changedQuality));
        string fingerprint = StreamManagerService.SourceFingerprint(second);
        Assert.Equal(64, fingerprint.Length);
        Assert.DoesNotContain("credential", fingerprint);
    }

    [Fact]
    public void SourceFingerprint_ExplicitNullFieldsAreEquivalentToEmptyFields()
    {
        var nullFields = new ChannelConfig { Platform = null!, Url = null!, Quality = null!, Cookies = null! };
        var emptyFields = new ChannelConfig { Platform = "", Url = "", Quality = "", Cookies = "" };
        Assert.Equal(StreamManagerService.SourceFingerprint(emptyFields), StreamManagerService.SourceFingerprint(nullFields));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredOrCancelledProbe_DoesNotQuarantineRoutesOrConsumeBudget(bool cancelled)
    {
        CancellationToken testCancellation = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        DateTime now = DateTime.UtcNow;
        var session = scope.InstallSentinelSession("probe-session", now.AddMinutes(-5));
        var state = new HuyaChannelLineState(StreamManagerService.SourceFingerprint(scope.Channel));
        var current = new HuyaLineCandidate("TX", new Uri("https://tx.huya.com/live"), "local-test", "m3u8", "", "");
        var alternate = new HuyaLineCandidate("AL", new Uri("https://al.huya.com/live"), "local-test", "m3u8", "", "");
        long generation = state.BindSession(session.SessionId, current.Key, now.AddMinutes(-5));
        SetSessionGeneration(session, generation);
        PrivateDictionary<HuyaChannelLineState>(scope.Service, "_huyaLineStates")[scope.Channel.Id] = state;

        // A failed current-route result would quarantine TX if an invalid batch leaked
        // into processing. No live HTTP, FFmpeg process, or decoder is involved.
        var results = new[] { new HuyaLineProbeResult(current.Key, false, "LengthMismatch", 1, 0, 0, TimeSpan.Zero) };
        DateTime completed = cancelled ? now : now.AddSeconds(-90);
        DateTime started = completed.AddSeconds(-5);
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        object batch = NestedConstructor("HuyaProbeBatch").Invoke([results, cancelled, completed]);
        Type batchType = batch.GetType();
        object task = typeof(Task).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == nameof(Task.FromResult) && method.IsGenericMethodDefinition)
            .MakeGenericMethod(batchType).Invoke(null, [batch])!;
        object job = NestedConstructor("HuyaProbeJob").Invoke([
            Guid.NewGuid(), started, StreamManagerService.SourceFingerprint(scope.Channel), session.SessionId,
            generation, current.Key, extractor, new[] { current, alternate }, cancellation, task
        ]);
        object jobs = PrivateField("_huyaProbeJobs").GetValue(scope.Service)!;
        jobs.GetType().GetProperty("Item")!.SetValue(jobs, job, [scope.Channel.Id]);

        await ((Task)PrivateMethod("ProcessHuyaProbesAsync").Invoke(scope.Service,
            [new[] { scope.Channel }, testCancellation])!).WaitAsync(TestTimeout, testCancellation);

        Assert.False(state.IsLineIsolated(current.Key, DateTime.UtcNow));
        Assert.Null(state.AllCandidatesRetryAtUtc);
        Assert.Null(scope.Budget.LastActionAtUtc);
        Assert.Equal(0, (int)jobs.GetType().GetProperty("Count")!.GetValue(jobs)!);
        Assert.Same(session, GetSessions(scope.Service)[scope.Channel.Id]);
        Assert.Equal(0, Globals.Metrics.GetValueOrDefault(scope.Channel.Id)?.StartCount ?? 0);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("source-changed")]
    [InlineData("old-session")]
    public async Task InvalidRecoveryContext_IsRejectedBeforeBudgetOrProcessAccess(string scenario)
    {
        CancellationToken testCancellation = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var current = scope.InstallSentinelSession("current-session", DateTime.UtcNow);
        var expected = scenario == "old-session" ? SentinelSession("old-session", DateTime.UtcNow) : current;
        if (scenario != "old-session") scope.ReplaceConfiguredChannel(disabled: scenario == "disabled");

        bool recovered = await ((Task<bool>)PrivateMethod("TryRecoverChannelAsync").Invoke(scope.Service,
            [scope.Channel, expected, "ffmpeg-exited", testCancellation, null, null, null])!)
            .WaitAsync(TestTimeout, testCancellation);

        Assert.False(recovered);
        Assert.Null(scope.Budget.LastActionAtUtc);
        DateTime now = DateTime.UtcNow;
        Assert.Equal(now, scope.Budget.GetRetryAt(current.SessionId, now));
        Assert.Same(current, GetSessions(scope.Service)[scope.Channel.Id]);
        Assert.Equal(0, Globals.Metrics.GetValueOrDefault(scope.Channel.Id)?.StartCount ?? 0);
        Assert.False(scope.Extractor.Entered.IsCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisableOrSourceChangeDuringRecoveryResolution_PreventsLateFfmpegCreation(bool disabled)
    {
        CancellationToken testCancellation = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        Task start = scope.StartGuardedAsync(testCancellation);
        await scope.Extractor.Entered.WaitAsync(TestTimeout, testCancellation);
        Assert.False(start.IsCompleted);

        scope.ReplaceConfiguredChannel(disabled);
        scope.Extractor.Complete();
        await start.WaitAsync(TestTimeout, testCancellation);

        Assert.Empty(GetSessions(scope.Service));
        Assert.Null(scope.Budget.LastActionAtUtc);
        Assert.DoesNotContain("已启动推流", scope.Status.Message);
        Assert.DoesNotContain("FFmpeg 进程启动失败", scope.Status.Message);
        Assert.True(Globals.Metrics.TryGetValue(scope.Channel.Id, out var metrics));
        Assert.Equal(0, metrics!.StartCount);
        Assert.Equal(0, metrics.ErrorCount);
        Assert.Empty(Directory.EnumerateFiles(scope.ChannelDirectory, "ffmpeg*.log"));
    }

    [Theory]
    [InlineData("LengthMismatch")]
    [InlineData("UnsafePlaylistUri")]
    [InlineData("Healthy")]
    public async Task VerifiedAlternative_CommitsOneSwitchAndStopsOldSessionWithoutLaunchingFfmpeg(string currentResult)
    {
        CancellationToken testCancellation = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        if (currentResult != "LengthMismatch")
        {
            DateTime now = DateTime.UtcNow;
            int stallSeconds = currentResult == "UnsafePlaylistUri" ? 12 : 33;
            DateTime lastOutput = now.AddSeconds(-stallSeconds);
            RecordExpiredSkips(fixture, lastOutput, lastOutput.AddSeconds(6));
            // Maxixi also stalled for 10-19 seconds at a time, before the 30-second
            // generic process-rebuild threshold. Both cases need a validated backup.
            WriteManifest(scope, 100, lastOutput);
        }
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            SuccessfulAlternativeResults(fixture.Candidates, currentResult), extractor, cancellation);

        await ProcessProbesAsync(scope, testCancellation).WaitAsync(TestTimeout, testCancellation);

        // This exercises route selection, budget commit and controlled stop. Re-parsing
        // intentionally fails for "integration-test" after ResetSource removes the fake
        // extractor: no real HTTP request or positive FFmpeg launch is being claimed.
        Assert.Equal(fixture.Candidates[1].Key, fixture.State.SelectedLineKey);
        Assert.Equal(fixture.Generation + 1, fixture.State.Generation);
        Assert.True(fixture.State.IsLineIsolated(fixture.Candidates[0].Key, DateTime.UtcNow));
        Assert.Empty(GetSessions(scope.Service));
        Assert.NotNull(scope.Budget.LastActionAtUtc);
        Assert.Equal(1, BudgetActionCount(scope.Budget));
        Assert.Equal(DateTime.MaxValue, scope.Budget.GetRetryAt(fixture.Session.SessionId, DateTime.UtcNow));
        Assert.True(Globals.Metrics.TryGetValue(scope.Channel.Id, out var metrics));
        Assert.Equal(1, metrics!.RestartCount);
        Assert.Equal("huya-line-switch", metrics.LastRestartReason);
        Assert.Equal(0, metrics.StartCount);
        Assert.False(scope.Extractor.Entered.IsCompleted);
        Assert.Empty(Directory.EnumerateFiles(scope.ChannelDirectory, "ffmpeg*.log"));

        DateTime? committedAt = scope.Budget.LastActionAtUtc;
        bool repeated = await ((Task<bool>)PrivateMethod("TryRecoverChannelAsync").Invoke(scope.Service,
            [scope.Channel, fixture.Session, "ffmpeg-exited", testCancellation, null, null, null])!)
            .WaitAsync(TestTimeout, testCancellation);
        Assert.False(repeated);
        Assert.Equal(committedAt, scope.Budget.LastActionAtUtc);
        Assert.Equal(1, BudgetActionCount(scope.Budget));
        Assert.Equal(1, metrics.RestartCount);
    }

    [Fact]
    public async Task ProbeFromDifferentSessionRouteGeneration_DoesNotCommitOrConsumeBudget()
    {
        CancellationToken testCancellation = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        SetSessionGeneration(fixture.Session, fixture.Generation + 1);
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            SuccessfulAlternativeResults(fixture.Candidates), extractor, cancellation);

        await ProcessProbesAsync(scope, testCancellation).WaitAsync(TestTimeout, testCancellation);

        Assert.False(fixture.State.IsLineIsolated(fixture.Candidates[0].Key, DateTime.UtcNow));
        Assert.Equal(fixture.Candidates[0].Key, fixture.State.SelectedLineKey);
        Assert.Null(scope.Budget.LastActionAtUtc);
        Assert.Equal(0, BudgetActionCount(scope.Budget));
        Assert.Same(fixture.Session, GetSessions(scope.Service)[scope.Channel.Id]);
    }

    [Theory]
    [InlineData("LengthMismatch")]
    [InlineData("UnsafePlaylistUri")]
    [InlineData("Healthy")]
    public async Task FaultClearedWhileWaitingForCommit_DoesNotSwitchOrConsumeBudget(string currentResult)
    {
        CancellationToken testCancellation = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        DateTime now = DateTime.UtcNow;
        WriteManifest(scope, 99, now.AddSeconds(-40));
        if (currentResult != "LengthMismatch")
        {
            RecordExpiredSkips(fixture, now.AddSeconds(-16), now.AddSeconds(-10));
            // This remains fresh after output resumes. It cannot authorize a switch
            // that depended on a stalled production session at selection time.
            fixture.State.RecordTransportFailure(fixture.Session.SessionId, fixture.Generation,
                "segment-98", now.AddSeconds(-2), now);
        }
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            SuccessfulAlternativeResults(fixture.Candidates, currentResult), extractor, cancellation);
        using var startupLock = new SemaphoreSlim(0, 1);
        PrivateDictionary<SemaphoreSlim>(scope.Service, "_startupLocks")[scope.Channel.Id] = startupLock;
        Task? processing = null;
        bool released = false;
        try
        {
            processing = ProcessProbesAsync(scope, testCancellation);
            Assert.False(processing.IsCompleted);
            Assert.Null(scope.Budget.LastActionAtUtc);

            // The stale output justified probing, but it recovers while the per-channel
            // operation gate is held. Final commit must re-read it, not trust selection.
            // Even a new sequence that still exceeds the stall threshold proves the
            // output advanced since the probe began. The commit must be cancelled.
            WriteManifest(scope, 100, currentResult == "Healthy" ? DateTime.UtcNow.AddSeconds(-35) : DateTime.UtcNow);
            startupLock.Release();
            released = true;
            await processing.WaitAsync(TestTimeout, testCancellation);

            Assert.Equal(fixture.Candidates[0].Key, fixture.State.SelectedLineKey);
            if (currentResult != "LengthMismatch")
                Assert.False(fixture.State.IsLineIsolated(fixture.Candidates[0].Key, DateTime.UtcNow));
            Assert.Null(scope.Budget.LastActionAtUtc);
            Assert.Equal(0, BudgetActionCount(scope.Budget));
            Assert.Same(fixture.Session, GetSessions(scope.Service)[scope.Channel.Id]);
            Assert.Equal(0, Globals.Metrics.GetValueOrDefault(scope.Channel.Id)?.RestartCount ?? 0);
        }
        finally
        {
            if (!released) startupLock.Release();
            // Always drain the blocked operation before scope shutdown, even when an
            // assertion or fixture write fails and the runner cancels the test.
            if (processing != null)
            {
#pragma warning disable xUnit1051
                await processing.WaitAsync(TestTimeout, CancellationToken.None);
#pragma warning restore xUnit1051
            }
        }
    }

    [Theory]
    [InlineData(-8, null, 35)]   // One skip and a stalled output.
    [InlineData(-150, -140, 35)] // Expired evidence and a stalled output.
    [InlineData(-16, -10, 1)]    // Sustained loss followed by fresh output.
    public async Task UnverifiableCurrentRoute_DoesNotSwitchWithoutSustainedLossAndStall(
        int firstSkipOffset, int? secondSkipOffset, int manifestAge)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        DateTime now = DateTime.UtcNow;
        RecordExpiredSkips(fixture, now.AddSeconds(firstSkipOffset));
        if (secondSkipOffset.HasValue) RecordExpiredSkips(fixture, now.AddSeconds(secondSkipOffset.Value));
        WriteManifest(scope, 100, now.AddSeconds(-manifestAge));
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            SuccessfulAlternativeResults(fixture.Candidates, "UnsafePlaylistUri"), extractor, cancellation);

        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);

        Assert.Equal(fixture.Candidates[0].Key, fixture.State.SelectedLineKey);
        Assert.NotEqual("huya-line-switch", Globals.Metrics.GetValueOrDefault(scope.Channel.Id)?.LastRestartReason);
    }

    [Fact]
    public async Task RepeatedDistinctProduction404sAndFrozenOutputSwitchUnverifiableRouteToTestedBackup()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        DateTime now = DateTime.UtcNow;
        WriteManifest(scope, 100, now.AddSeconds(-40));
        foreach (var (seq, offset) in new[] { (201, -10), (202, -7) })
            fixture.State.RecordTransportFailure(fixture.Session.SessionId, fixture.Generation,
                $"playlist=0;sequence={seq}", now.AddSeconds(offset), now);
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            SuccessfulAlternativeResults(fixture.Candidates, "UnsafePlaylistUri"), extractor, cancellation);

        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);
        Assert.Equal(fixture.Candidates[1].Key, fixture.State.SelectedLineKey);
        Assert.Equal(1, BudgetActionCount(scope.Budget));
        Assert.Equal("huya-line-switch", Globals.Metrics[scope.Channel.Id].LastRestartReason);
    }

    [Fact]
    public async Task ProductionStallBeginsDuringOrdinaryProbe_UsesItsVerifiedAlternative()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        DateTime now = DateTime.UtcNow;
        WriteManifest(scope, 100, now.AddSeconds(-23));
        // A normal batch started 20 seconds ago on two identified transfer failures.
        // Output was then only 3 seconds old and FFmpeg had not reported expired input.
        fixture.State.RecordTransportFailure(fixture.Session.SessionId, fixture.Generation,
            "segment-98", now.AddSeconds(-25), now.AddSeconds(-25));
        fixture.State.RecordTransportFailure(fixture.Session.SessionId, fixture.Generation,
            "segment-99", now.AddSeconds(-22), now.AddSeconds(-22));
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            SuccessfulAlternativeResults(fixture.Candidates, "UnsafePlaylistUri"), extractor, cancellation,
            probeSeconds: 20);
        RecordExpiredSkips(fixture, now.AddSeconds(-15), now.AddSeconds(-9));

        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);

        Assert.Equal(fixture.Candidates[1].Key, fixture.State.SelectedLineKey);
        Assert.Equal(1, BudgetActionCount(scope.Budget));
        Assert.Equal("huya-line-switch", Globals.Metrics[scope.Channel.Id].LastRestartReason);
    }

    [Fact]
    public async Task ProductionStallDuringHealthyCurrentOnlyProbe_PromotesOneBatchToVerifyBackup()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var handler = new AdvancingPlaylistHandler();
        using var client = new HttpClient(handler);
        using var extractor = new DisposableHuyaExtractor();
        await using var scope = new RecoveryTestScope(client);
        scope.Channel.Platform = "huya";
        // No status means even an unexpected recovery commit cannot launch FFmpeg
        // or resolve a live channel. We still assert that no such commit happened.
        lock (Globals.StatusLock) Globals.ChannelStatuses.Remove(scope.Status);
        var fixture = InstallFreshSwitchFixture(scope);
        var candidates = new JsonArray();
        foreach (var line in fixture.Candidates)
            candidates.Add(new JsonObject { ["sCdnType"] = line.CdnType, ["sHlsUrl"] = line.BaseUrl,
                ["sStreamName"] = line.StreamName });
        Assert.True(extractor.InstallCandidates(candidates, "OD"));
        Globals.Extractors[scope.Channel.Id] = extractor;

        DateTime now = DateTime.UtcNow;
        WriteManifest(scope, 100, now.AddSeconds(-23));
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            [SuccessfulAlternativeResults(fixture.Candidates, "Healthy")[0]], extractor, cancellation,
            probeSeconds: 20);
        RecordExpiredSkips(fixture, now.AddSeconds(-15), now.AddSeconds(-9));
        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);

        object jobs = PrivateField("_huyaProbeJobs").GetValue(scope.Service)!;
        Assert.Equal(1, (int)jobs.GetType().GetProperty("Count")!.GetValue(jobs)!);
        object followUp = jobs.GetType().GetProperty("Item")!.GetValue(jobs, [scope.Channel.Id])!;
        var batch = (Task)followUp.GetType().GetProperty("Task")!.GetValue(followUp)!;
        await batch.WaitAsync(TestTimeout, token);

        object result = batch.GetType().GetProperty("Result")!.GetValue(batch)!;
        var routes = (IReadOnlyList<HuyaLineProbeResult>)result.GetType().GetProperty("Results")!.GetValue(result)!;
        Assert.Contains(routes, route => route.LineKey == fixture.Candidates[1].Key &&
            route.Success && route.SampleCount == 2);
        Assert.Equal(2, handler.AlSegments);
        WriteManifest(scope, 101, DateTime.UtcNow);
        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);
        Assert.Equal(0, (int)jobs.GetType().GetProperty("Count")!.GetValue(jobs)!);
        Assert.Null(scope.Budget.LastActionAtUtc);
        Assert.Same(fixture.Session, GetSessions(scope.Service)[scope.Channel.Id]);
    }

    private sealed class AdvancingPlaylistHandler(bool unsupportedTxChild = false) : HttpMessageHandler
    {
        private int _sequence;
        internal int AlSegments { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            Assert.Contains(uri.Host, new[] { "al.huya.com", "tx.huya.com" });
            HttpContent body;
            if (unsupportedTxChild && uri.Host == "tx.huya.com")
            {
                body = new StringContent("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2800000\nhttp://192.0.2.1/live.m3u8\n");
            }
            else if (uri.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal))
            {
                int seq = ++_sequence;
                body = new StringContent($"#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:{seq}\n#EXTINF:3,\ns{seq}.ts\n");
            }
            else
            {
                if (uri.Host == "al.huya.com") AlSegments++;
                byte[] data = new byte[188 * 3];
                for (int offset = 0; offset < data.Length; offset += 188)
                {
                    data[offset] = 0x47;
                    data[offset + 3] = 0x10;
                }
                body = new ByteArrayContent(data);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaxixiFinalSkipsAreRecheckedAfterRealBackupProbeAndCommitLock(bool evidenceExpires)
    {
        var token = TestContext.Current.CancellationToken;
        using var gate = new BackupProbeGate(new AdvancingPlaylistHandler(unsupportedTxChild: true), unavailable: false);
        using var client = new HttpClient(gate);
        using var extractor = new DisposableHuyaExtractor();
        await using var scope = new RecoveryTestScope(client);
        var fixture = InstallRunningHuyaSession(scope, extractor);
        scope.EnableOnDemandWithActiveViewer();
        // Exercise the real switch and old-process stop, without launching another
        // FFmpeg or resolving a real broadcaster after the controlled shutdown.
        lock (Globals.StatusLock) Globals.ChannelStatuses.Remove(scope.Status);
        var start = DateTime.UtcNow;
        WriteManifest(scope, 911, start.AddSeconds(-1));
        // The third and fourth drops belong to different segments in the same second.
        // A probe at :45/:46 saw losses from :12, :13, :34 and :34.
        var offsets = new[] { -33.0, -32.0, -11.0, -10.8 };
        var lastLoss = start.AddSeconds(offsets[^1]);
        for (int index = 0; index < offsets.Length; index++)
            fixture.State.RecordFinalSegmentLoss(fixture.Session.SessionId, fixture.Generation,
                $"playlist=0;sequence={900 + index}", start.AddSeconds(offsets[index]), start);

        Assert.True((bool)PrivateMethod("TryScheduleHuyaProbe").Invoke(scope.Service,
            [scope.Channel, fixture.Session, false, true, null, false])!);
        await gate.Entered.Task.WaitAsync(TestTimeout, token);
        object jobs = PrivateField("_huyaProbeJobs").GetValue(scope.Service)!;
        object pending = jobs.GetType().GetProperty("Item")!.GetValue(jobs, [scope.Channel.Id])!;
        var batch = (Task)pending.GetType().GetProperty("Task")!.GetValue(pending)!;
        WriteManifest(scope, 912, DateTime.UtcNow); // still advancing while the backup is measured
        gate.Release.TrySetResult();
        await batch.WaitAsync(TestTimeout, token);
        object result = batch.GetType().GetProperty("Result")!.GetValue(batch)!;
        var routes = (IReadOnlyList<HuyaLineProbeResult>)result.GetType().GetProperty("Results")!.GetValue(result)!;
        Assert.Contains(routes, line => line.LineKey == fixture.Candidates[0].Key && line.Category == "UnsafePlaylistUri" && line.SampleCount == 0);
        Assert.Contains(routes, line => line.LineKey == fixture.Candidates[1].Key && line.Success && line.SampleCount == 2);
        Assert.Equal(2, gate.SegmentRequests);

        var startup = PrivateDictionary<SemaphoreSlim>(scope.Service, "_startupLocks")
            .GetOrAdd(scope.Channel.Id, _ => new SemaphoreSlim(1, 1));
        await startup.WaitAsync(token);
        var processing = ProcessProbesAsync(scope, token);
        try
        {
            Assert.False(processing.IsCompleted);
            Assert.Null(scope.Budget.LastActionAtUtc);
            if (evidenceExpires)
            {
                // Measure against the actual timestamps, not an independent fixed delay:
                // probe and session still match; only the last confirmed skip expires.
                var remaining = lastLoss.AddSeconds(MediaRecoveryPolicy.StableOutputSeconds).AddMilliseconds(50) - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
            }
            WriteManifest(scope, 913, DateTime.UtcNow);
        }
        finally
        {
            startup.Release();
            // The test cancellation must not leave a real process awaiting a disposed gate.
#pragma warning disable xUnit1051
            await processing.WaitAsync(TestTimeout, CancellationToken.None);
#pragma warning restore xUnit1051
        }
        Assert.Equal(fixture.Candidates[evidenceExpires ? 0 : 1].Key, fixture.State.SelectedLineKey);
        Assert.Equal(!evidenceExpires, fixture.State.IsLineIsolated(fixture.Candidates[0].Key, DateTime.UtcNow));
        Assert.Equal(evidenceExpires ? 0 : 1, BudgetActionCount(scope.Budget));
        if (evidenceExpires)
        {
            Assert.Same(fixture.Session, GetSessions(scope.Service)[scope.Channel.Id]);
            Assert.False(fixture.Session.Process.HasExited);
        }
        else
        {
            Assert.False(GetSessions(scope.Service).ContainsKey(scope.Channel.Id));
            Assert.Contains("evidence=sustained-final-segment-loss",
                await File.ReadAllTextAsync(Path.Combine(scope.ChannelDirectory, "lifecycle.log"), token));
        }
    }

    [Theory]
    [InlineData("verified")]
    [InlineData("unavailable")]
    [InlineData("credentials-changed")]
    [InlineData("expired")]
    [InlineData("cancelled")]
    [InlineData("viewer-idle")]
    [InlineData("ordinary-exit")]
    public async Task ExitedSession_UsesFreshBackupProofBeforeSpendingOneRecovery(string scenario)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var gate = new BackupProbeGate(new AdvancingPlaylistHandler(), scenario == "unavailable");
        using var client = new HttpClient(gate);
        using var extractor = new DisposableHuyaExtractor();
        await using var scope = new RecoveryTestScope(client);
        // Suppress the post-commit start. The real recovery budget, session removal,
        // selected line and restart metrics still reflect each manager decision.
        lock (Globals.StatusLock) Globals.ChannelStatuses.Remove(scope.Status);
        var (session, state, generation, lines) = InstallRunningHuyaSession(scope, extractor);
        if (scenario is "viewer-idle" or "verified") scope.EnableOnDemandWithActiveViewer();
        var current = lines[0];
        var backup = lines[1];
        await ExitTestProcessAsync(session.Process, scenario != "ordinary-exit", token);
        Task RecoverAsync() => (Task)PrivateMethod("RecoverExitedChannelAsync")
            .Invoke(scope.Service, [scope.Channel, session, token])!;

        // An ordinary pre-exit batch, even a successful one, cannot stand in
        // for the backup measurement belonging to this terminal failure.
        using var oldProbe = new CancellationTokenSource();
        if (scenario == "verified")
        {
            var candidates = extractor.Candidates.ToArray();
            InstallCompletedProbe(scope, session, generation, candidates, SuccessfulAlternativeResults(candidates),
                extractor, oldProbe);
        }
        await RecoverAsync().WaitAsync(TestTimeout, token);
        if (scenario != "ordinary-exit")
        {
            await gate.Entered.Task.WaitAsync(TestTimeout, token);
            object jobs = PrivateField("_huyaProbeJobs").GetValue(scope.Service)!;
            var item = jobs.GetType().GetProperty("Item")!;
            object job = item.GetValue(jobs, [scope.Channel.Id])!;
            await RecoverAsync().WaitAsync(TestTimeout, token);
            Assert.Same(job, item.GetValue(jobs, [scope.Channel.Id]));
            Assert.Same(session, GetSessions(scope.Service)[scope.Channel.Id]);
            Assert.Null(scope.Budget.LastActionAtUtc);

            if (scenario == "verified")
            {
                lock (Globals.StatusLock) Globals.ChannelStatuses.Add(scope.Status);
                try
                {
                    // A real OnDemand request races the pending manager decision.
                    // Cancel the viewer only, leaving the service-owned probe alive.
                    using var viewer = CancellationTokenSource.CreateLinkedTokenSource(token);
                    viewer.CancelAfter(TimeSpan.FromMilliseconds(250));
                    Assert.False(await scope.Service.EnsureChannelStreamingAsync(scope.Channel.Id, viewer.Token)
                        .WaitAsync(TestTimeout, token));
                    Assert.Same(session, GetSessions(scope.Service)[scope.Channel.Id]);
                    Assert.Same(job, item.GetValue(jobs, [scope.Channel.Id]));
                    Assert.Null(scope.Budget.LastActionAtUtc);
                }
                finally { lock (Globals.StatusLock) Globals.ChannelStatuses.Remove(scope.Status); }
            }
            if (scenario == "expired")
                job.GetType().GetProperty("StartedAtUtc")!.SetValue(job, DateTime.UtcNow.AddMinutes(-2));
            if (scenario == "credentials-changed")
                lock (Globals.ConfigLock) scope.Channel.Cookies = "test=replaced";
            if (scenario == "cancelled")
                ((CancellationTokenSource)job.GetType().GetProperty("Cancellation")!.GetValue(job)!).Cancel();
            if (scenario == "viewer-idle")
                Globals.LastClientAccessTime[scope.Channel.Id] = DateTime.UtcNow.AddSeconds(-Globals.Config.IdleTimeoutSeconds - 1);
            gate.Release.TrySetResult();
            var batch = (Task)job.GetType().GetProperty("Task")!.GetValue(job)!;
            await batch.WaitAsync(TestTimeout, token);
            await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);
            if (scenario is "cancelled" or "expired")
            {
                Assert.Null(scope.Budget.LastActionAtUtc);
                int requestsBefore = gate.Hosts.Count;
                await RecoverAsync().WaitAsync(TestTimeout, token);
                Assert.Equal(requestsBefore, gate.Hosts.Count);
            }
        }

        Assert.Equal(scenario == "verified" ? backup.Key : current.Key, state.SelectedLineKey);
        Assert.All(gate.Hosts, host => Assert.Equal("al.huya.com", host));
        if (scenario == "ordinary-exit") Assert.Empty(gate.Hosts);
        if (scenario is "verified" or "unavailable" or "viewer-idle") Assert.Equal(2, gate.SegmentRequests);
        if (scenario is not ("credentials-changed" or "viewer-idle"))
        {
            // A stale repeat of the same manager callback must be harmless.
            await RecoverAsync().WaitAsync(TestTimeout, token);
            Assert.Equal(1, BudgetActionCount(scope.Budget));
            Assert.Equal(1, Globals.Metrics[scope.Channel.Id].RestartCount);
            Assert.Equal(scenario == "verified" ? "huya-line-switch" : "ffmpeg-exited",
                Globals.Metrics[scope.Channel.Id].LastRestartReason);
            Assert.False(GetSessions(scope.Service).ContainsKey(scope.Channel.Id));
        }
        else
        {
            Assert.Null(scope.Budget.LastActionAtUtc);
            Assert.Equal(0, Globals.Metrics.GetValueOrDefault(scope.Channel.Id)?.RestartCount ?? 0);
            Assert.False(state.IsLineIsolated(current.Key, DateTime.UtcNow));
            Assert.NotEqual("huya-line-switch", Globals.Metrics.GetValueOrDefault(scope.Channel.Id)?.LastRestartReason);
        }
    }

    [Fact]
    public async Task ConcurrentOnDemandViewers_PreserveRunningStalledSessionWhileBackupIsProbed()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var gate = new BackupProbeGate(new AdvancingPlaylistHandler(), unavailable: false);
        using var client = new HttpClient(gate);
        using var extractor = new DisposableHuyaExtractor();
        await using var scope = new RecoveryTestScope(client);
        var fixture = InstallRunningHuyaSession(scope, extractor);
        scope.EnableOnDemandWithActiveViewer();
        DateTime now = DateTime.UtcNow;
        WriteManifest(scope, 100, now.AddSeconds(-45));
        RecordExpiredSkips(fixture, now.AddSeconds(-22), now.AddSeconds(-15));
        Assert.True((bool)PrivateMethod("TryScheduleHuyaProbe").Invoke(scope.Service,
            [scope.Channel, fixture.Session, false, false, null, false])!);
        await gate.Entered.Task.WaitAsync(TestTimeout, token);
        object jobs = PrivateField("_huyaProbeJobs").GetValue(scope.Service)!;
        var item = jobs.GetType().GetProperty("Item")!;
        object pending = item.GetValue(jobs, [scope.Channel.Id])!;
        var batch = (Task)pending.GetType().GetProperty("Task")!.GetValue(pending)!;

        // Queue both viewers for the same channel before either can enter the startup path.
        var startup = PrivateDictionary<SemaphoreSlim>(scope.Service, "_startupLocks")
            .GetOrAdd(scope.Channel.Id, _ => new SemaphoreSlim(1, 1));
        await startup.WaitAsync(token);
        Task<bool> first, second;
        try
        {
            first = scope.Service.EnsureChannelStreamingAsync(scope.Channel.Id, token);
            second = scope.Service.EnsureChannelStreamingAsync(scope.Channel.Id, token);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally { startup.Release(); }
        Assert.All(await Task.WhenAll(first, second).WaitAsync(TestTimeout, token), Assert.False);
        Assert.False(fixture.Session.Process.HasExited);
        Assert.Same(fixture.Session, GetSessions(scope.Service)[scope.Channel.Id]);
        Assert.Same(pending, item.GetValue(jobs, [scope.Channel.Id]));
        Assert.False(batch.IsCompleted);
        Assert.Null(scope.Budget.LastActionAtUtc);

        // The output recovers while the original backup request completes normally.
        WriteManifest(scope, 101, DateTime.UtcNow);
        gate.Release.TrySetResult();
        await batch.WaitAsync(TestTimeout, token);
        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);
        Assert.Equal(2, gate.SegmentRequests);
        Assert.Same(fixture.Session, GetSessions(scope.Service)[scope.Channel.Id]);
        Assert.Null(scope.Budget.LastActionAtUtc);
        Assert.Equal(0, Globals.Metrics.GetValueOrDefault(scope.Channel.Id)?.RestartCount ?? 0);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.Found, false)] // Redirect with no Location is unverifiable.
    public async Task FlvExit_RebuildsCurrentCdnUnlessTheProbeConfirmsItFailed(HttpStatusCode currentStatus, bool switchExpected)
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new FlvExitProbe(currentStatus);
        using var client = new HttpClient(handler);
        using var extractor = new DisposableHuyaExtractor();
        await using var scope = new RecoveryTestScope(client);
        lock (Globals.StatusLock) Globals.ChannelStatuses.Remove(scope.Status);
        var (session, state, _, lines) = InstallRunningHuyaSession(scope, extractor, flv: true);
        await ExitTestProcessAsync(session.Process, timedOut: false, token);
        var wake = (SemaphoreSlim)PrivateField("_triggerSemaphore").GetValue(scope.Service)!;
        var notified = wake.WaitAsync(TestTimeout, token);
        var recover = (Task)PrivateMethod("RecoverExitedChannelAsync").Invoke(scope.Service, [scope.Channel, session, token])!;
        await recover.WaitAsync(TestTimeout, token);
        Assert.True(await notified);
        var jobs = PrivateField("_huyaProbeJobs").GetValue(scope.Service)!;
        var job = jobs.GetType().GetProperty("Item")!.GetValue(jobs, [scope.Channel.Id])!;
        Assert.True(((Task)job.GetType().GetProperty("Task")!.GetValue(job)!).IsCompleted);
        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);

        string[] expectedHosts = switchExpected ? ["al.huya.com", "hs.huya.com"] : ["al.huya.com"];
        Assert.Equal(expectedHosts, handler.Hosts.ToArray());
        Assert.Equal((switchExpected ? lines[1] : lines[0]).Key, state.SelectedLineKey);
        Assert.Equal(switchExpected, state.IsLineIsolated(lines[0].Key, DateTime.UtcNow));
        Assert.Equal(switchExpected ? "huya-line-switch" : "ffmpeg-exited", Globals.Metrics[scope.Channel.Id].LastRestartReason);
        Assert.Equal(1, BudgetActionCount(scope.Budget));
    }

    private sealed class FlvExitProbe(HttpStatusCode currentStatus) : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string> Hosts = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Hosts.Enqueue(uri.Host);
            Assert.EndsWith(".flv", uri.AbsolutePath);
            if (uri.Host == "al.huya.com" && currentStatus != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(currentStatus));
            byte[] body = new byte[128 * 1024];
            "FLV"u8.CopyTo(body);
            body[3] = 1;
            body[4] = 5;
            body[8] = 9;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    private sealed class BackupProbeGate(HttpMessageHandler inner, bool unavailable) : DelegatingHandler(inner)
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<string> Hosts = new();
        private int _segmentRequests;
        internal int SegmentRequests => Volatile.Read(ref _segmentRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Hosts.Enqueue(request.RequestUri!.Host);
            if (request.RequestUri.Host != "al.huya.com") return await base.SendAsync(request, token);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            // The failing backup still serves a valid playlist and one complete TS.
            if (request.RequestUri.AbsolutePath.EndsWith(".ts", StringComparison.Ordinal) &&
                Interlocked.Increment(ref _segmentRequests) == 2 && unavailable)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return await base.SendAsync(request, token);
        }
    }

    private static SwitchFixture InstallRunningHuyaSession(RecoveryTestScope scope, HuyaExtractor extractor, bool flv = false,
        string sessionId = "huya-test-session")
    {
        scope.Channel.Platform = "huya";
        var candidates = new JsonArray();
        foreach (string cdn in flv ? new[] { "AL", "HS" } : new[] { "TX", "AL" })
            candidates.Add(new JsonObject { ["sCdnType"] = cdn, [flv ? "sFlvUrl" : "sHlsUrl"] = $"https://{cdn.ToLowerInvariant()}.huya.com/live", ["sStreamName"] = "test" });
        Assert.True(extractor.InstallCandidates(candidates, "OD"));
        Assert.True(extractor.TrySelectLine(extractor.Candidates[0].Key));
        Globals.Extractors[scope.Channel.Id] = extractor;
        var state = new HuyaChannelLineState(StreamManagerService.SourceFingerprint(scope.Channel));
        PrivateDictionary<HuyaChannelLineState>(scope.Service, "_huyaLineStates")[scope.Channel.Id] = state;
        DateTime created = DateTime.UtcNow.AddMinutes(-5);
        long generation = state.BindSession(sessionId, extractor.Candidates[0].Key, created);
        Directory.CreateDirectory(scope.ChannelDirectory);
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
        if (OperatingSystem.IsWindows()) start.ArgumentList.Add("/d");
        var process = Process.Start(start)!;
        var session = new StreamingSession(scope.Channel.Id, process, Path.Combine(scope.ChannelDirectory, "exit.log"),
            _ => { }, sessionId, generation, isHuyaFlv: flv);
        typeof(StreamingSession).GetField("<CreatedAtUtc>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, created);
        GetSessions(scope.Service)[scope.Channel.Id] = session;
        return new(session, state, generation, extractor.Candidates.ToArray());
    }

    private static async Task ExitTestProcessAsync(Process process, bool timedOut, CancellationToken token)
    {
        if (timedOut)
        {
            // Replay FFmpeg's stderr over a real pipe, including the exit/EOF race.
            await process.StandardInput.WriteLineAsync("echo [http @ abc] Error reading HTTP response: Error number -138 occurred 1>&2");
            await process.StandardInput.WriteLineAsync("echo [hls @ abc] Failed to reload playlist 0 1>&2");
            await process.StandardInput.WriteLineAsync("echo [hls @ abc] skipping 7 segments ahead, expired from playlists 1>&2");
            await process.StandardInput.WriteLineAsync("echo [in#0/hls @ abc] Error during demuxing: Error number -138 occurred 1>&2");
        }
        await process.StandardInput.WriteLineAsync(timedOut ? "exit 1" : "exit 0");
        process.StandardInput.Close();
        await process.WaitForExitAsync(token).WaitAsync(TestTimeout, token);
    }

    [Fact]
    public async Task OutputAdvancesDuringProbe_DoesNotUseTheOldStallToSelectBackup()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var scope = new RecoveryTestScope();
        var fixture = InstallFreshSwitchFixture(scope);
        DateTime now = DateTime.UtcNow;
        RecordExpiredSkips(fixture, now.AddSeconds(-30), now.AddSeconds(-23));
        WriteManifest(scope, 99, now.AddSeconds(-32));
        using var extractor = new DisposableHuyaExtractor();
        using var cancellation = new CancellationTokenSource();
        InstallCompletedProbe(scope, fixture.Session, fixture.Generation, fixture.Candidates,
            SuccessfulAlternativeResults(fixture.Candidates, "UnsafePlaylistUri"), extractor, cancellation,
            probeSeconds: 20);
        WriteManifest(scope, 100, now.AddSeconds(-12));

        await ProcessProbesAsync(scope, token).WaitAsync(TestTimeout, token);

        Assert.Equal(fixture.Candidates[0].Key, fixture.State.SelectedLineKey);
        Assert.Null(scope.Budget.LastActionAtUtc);
        Assert.Same(fixture.Session, GetSessions(scope.Service)[scope.Channel.Id]);
    }

    private static void WriteManifest(RecoveryTestScope scope, long sequence, DateTime writtenAt)
    {
        Directory.CreateDirectory(scope.ChannelDirectory);
        string path = Path.Combine(scope.ChannelDirectory, "stream.m3u8");
        File.WriteAllText(path, $"#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:{sequence}\n#EXTINF:3,\na.ts\n");
        File.SetLastWriteTimeUtc(path, writtenAt);
    }

    private static void RecordExpiredSkips(SwitchFixture fixture, params DateTime[] timestamps)
    {
        foreach (DateTime at in timestamps)
            fixture.State.RecordExpiredSegmentSkip(fixture.Session.SessionId, fixture.Generation, at, at);
    }

    private sealed record SwitchFixture(StreamingSession Session, HuyaChannelLineState State,
        long Generation, HuyaLineCandidate[] Candidates);

    private static SwitchFixture InstallFreshSwitchFixture(RecoveryTestScope scope)
    {
        DateTime now = DateTime.UtcNow;
        var session = scope.InstallSentinelSession("switch-session", now.AddMinutes(-5));
        HuyaLineCandidate[] candidates =
        [
            new("TX", new Uri("https://tx.huya.com/live"), "local-test", "m3u8", "", ""),
            new("AL", new Uri("https://al.huya.com/live"), "local-test", "m3u8", "", "")
        ];
        var state = new HuyaChannelLineState(StreamManagerService.SourceFingerprint(scope.Channel));
        long generation = state.BindSession(session.SessionId, candidates[0].Key, now.AddMinutes(-5));
        SetSessionGeneration(session, generation);
        PrivateDictionary<HuyaChannelLineState>(scope.Service, "_huyaLineStates")[scope.Channel.Id] = state;
        return new(session, state, generation, candidates);
    }

    private static HuyaLineProbeResult[] SuccessfulAlternativeResults(HuyaLineCandidate[] candidates,
        string currentResult = "LengthMismatch") =>
    [
        new(candidates[0].Key, currentResult == "Healthy", currentResult,
            currentResult == "Healthy" ? 0.15 : double.PositiveInfinity, currentResult == "Healthy" ? 2 : 0,
            576, TimeSpan.FromMilliseconds(10)),
        new(candidates[1].Key, true, "Healthy", 0.2, 2, 188 * 6, TimeSpan.FromMilliseconds(20))
    ];

    private static void InstallCompletedProbe(RecoveryTestScope scope, StreamingSession session,
        long generation, HuyaLineCandidate[] candidates, HuyaLineProbeResult[] results,
        HuyaExtractor extractor, CancellationTokenSource cancellation, int probeSeconds = 1)
    {
        DateTime completed = DateTime.UtcNow;
        DateTime started = completed.AddSeconds(-probeSeconds);
        object batch = NestedConstructor("HuyaProbeBatch").Invoke([results, false, completed]);
        object task = typeof(Task).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == nameof(Task.FromResult) && method.IsGenericMethodDefinition)
            .MakeGenericMethod(batch.GetType()).Invoke(null, [batch])!;
        object job = NestedConstructor("HuyaProbeJob").Invoke([
            Guid.NewGuid(), started, StreamManagerService.SourceFingerprint(scope.Channel),
            session.SessionId, generation, candidates[0].Key, extractor, candidates, cancellation, task
        ]);
        var state = PrivateDictionary<HuyaChannelLineState>(scope.Service, "_huyaLineStates")[scope.Channel.Id];
        state.MarkProbeStarted(started);
        var outputAtStart = HlsOutputProgress.Read(Path.Combine(scope.ChannelDirectory, "stream.m3u8"));
        const BindingFlags properties = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        job.GetType().GetProperty("OutputAtStart", properties)!.SetValue(job, outputAtStart);
        job.GetType().GetProperty("StartedForStalledLoss", properties)!
            .SetValue(job, state.HasStalledLossOutput(session.SessionId, generation, started, outputAtStart));
        object jobs = PrivateField("_huyaProbeJobs").GetValue(scope.Service)!;
        jobs.GetType().GetProperty("Item")!.SetValue(jobs, job, [scope.Channel.Id]);
    }

    private static Task ProcessProbesAsync(RecoveryTestScope scope, CancellationToken cancellationToken) =>
        (Task)PrivateMethod("ProcessHuyaProbesAsync").Invoke(scope.Service, [new[] { scope.Channel }, cancellationToken])!;

    private static int BudgetActionCount(AutomaticRecoveryBudget budget) =>
        ((Queue<DateTime>)typeof(AutomaticRecoveryBudget).GetField("_actions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(budget)!).Count;

    private static void SetSessionGeneration(StreamingSession session, long generation) =>
        typeof(StreamingSession).GetField("<RouteGeneration>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, generation);

    private static ChannelConfig Source() => new()
    {
        Id = "source", Name = "source", Platform = "huya", Url = "https://www.huya.com/local-test",
        Quality = "OD", Cookies = "test=credential"
    };

    private static MethodInfo PrivateMethod(string name) =>
        typeof(StreamManagerService).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"未找到测试目标方法：{name}");

    private static FieldInfo PrivateField(string name) =>
        typeof(StreamManagerService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"未找到测试目标字段：{name}");

    private static ConstructorInfo NestedConstructor(string name) =>
        typeof(StreamManagerService).GetNestedType(name, BindingFlags.NonPublic)!
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .OrderByDescending(constructor => constructor.GetParameters().Length).First();

    private static ConcurrentDictionary<string, TValue> PrivateDictionary<TValue>(StreamManagerService service, string name) =>
        (ConcurrentDictionary<string, TValue>)PrivateField(name).GetValue(service)!;

    private static ConcurrentDictionary<string, StreamingSession> GetSessions(StreamManagerService service) =>
        PrivateDictionary<StreamingSession>(service, "_sessions");

    private static StreamingSession SentinelSession(string sessionId, DateTime createdAtUtc)
    {
        // Intentionally has no Process, readers or log handles. Most tests exit before
        // touching resources; the positive switch test explicitly exercises only the
        // null-safe controlled disposal. No process is ever constructed here.
        var session = (StreamingSession)RuntimeHelpers.GetUninitializedObject(typeof(StreamingSession));
        typeof(StreamingSession).GetField("<SessionId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, sessionId);
        typeof(StreamingSession).GetField("<CreatedAtUtc>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, createdAtUtc);
        return session;
    }

    private sealed class DisposableHuyaExtractor : HuyaExtractor, IDisposable
    {
        internal DisposableHuyaExtractor() : base(null) { }
        public override Task<string?> GetStreamUrlAsync(string url, string quality) =>
            throw new InvalidOperationException("The test extractor only serves preinstalled candidates.");
        public void Dispose() => _httpClient.Dispose();
    }

    private sealed class DelayedExtractor : BaseExtractor, IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string _source;
        private int _lookupCount;
        internal DelayedExtractor(string id) : base(null) =>
            _source = $"file:///D:/Devtools/Codex/LiveStreamGateway/huya-failover-fix-20261113/nonexistent-{id}.ts";
        internal Task Entered => _entered.Task;
        internal int LookupCount => Volatile.Read(ref _lookupCount);
        public override Task<string?> GetStreamUrlAsync(string url, string quality)
        {
            Interlocked.Increment(ref _lookupCount);
            _entered.TrySetResult();
            return _result.Task;
        }
        internal void Complete() => _result.TrySetResult(_source);
        internal void ReportOffline() => _result.TrySetException(new Exception("Not Live"));
        internal void ReportEnded() => _result.TrySetException(new Exception("Not Live (未开播)：YouTube 直播已结束。"));
        internal void ReportAuthenticationError() => _result.TrySetException(new Exception("Cookie Invalid"));
        public void Dispose() => _httpClient.Dispose();
    }

    private sealed class RecoveryTestScope : IAsyncDisposable
    {
        private readonly StreamManagerService? _previousStreamManager = Globals.StreamManager;
        private readonly List<StreamingSession> _sentinels = [];
        private string? _previousStreamingMode;
        private Task? _start;
        internal RecoveryTestScope(HttpClient? probeClient = null,
            Func<ChannelConfig, CancellationToken, Task<YouTubeLiveSource>>? resolveYouTube = null,
            Func<string, string?, Task<PlatformCookieStatus>>? verifyCookie = null)
        {
            string id = "huya-recovery-test-" + Guid.NewGuid().ToString("N");
            Channel = new ChannelConfig
            {
                Id = id, Name = id, Platform = "integration-test", Url = "integration-test://local-only/" + id,
                Quality = "OD", Cookies = ""
            };
            Status = new ChannelStatus { Id = id, Name = id, State = ChannelState.Ready };
            Extractor = new DelayedExtractor(id);
            Service = probeClient == null && resolveYouTube == null && verifyCookie == null ? new StreamManagerService()
                : new StreamManagerService(probeClient ?? new HttpClient(), resolveYouTube, verifyCookie);
            Budget = new AutomaticRecoveryBudget();
            PrivateDictionary<AutomaticRecoveryBudget>(Service, "_automaticRecoveryBudgets")[id] = Budget;
            Globals.Extractors[id] = Extractor;
            lock (Globals.ConfigLock) Globals.Config.Channels.Add(Channel);
            lock (Globals.StatusLock) Globals.ChannelStatuses.Add(Status);
        }
        internal StreamManagerService Service { get; }
        internal ChannelConfig Channel { get; }
        internal ChannelStatus Status { get; }
        internal DelayedExtractor Extractor { get; }
        internal AutomaticRecoveryBudget Budget { get; }
        internal string ChannelDirectory => Path.Combine(Globals.HLS_FULL_PATH, Channel.Id);
        internal void EnableOnDemandWithActiveViewer()
        {
            lock (Globals.ConfigLock)
            {
                _previousStreamingMode = Globals.Config.StreamingMode;
                Globals.Config.StreamingMode = "OnDemand";
            }
            Globals.LastClientAccessTime[Channel.Id] = DateTime.UtcNow;
        }
        internal StreamingSession InstallSentinelSession(string id, DateTime createdAtUtc)
        {
            var session = SentinelSession(id, createdAtUtc);
            _sentinels.Add(session);
            GetSessions(Service)[Channel.Id] = session;
            return session;
        }
        internal Task StartGuardedAsync(CancellationToken cancellationToken) =>
            _start = (Task)PrivateMethod("StartSingleChannelGuardedAsync").Invoke(Service,
                [Channel, Status, cancellationToken, StreamManagerService.SourceFingerprint(Channel)])!;
        internal void ReplaceConfiguredChannel(bool disabled)
        {
            lock (Globals.ConfigLock)
            {
                int index = Globals.Config.Channels.FindIndex(item => item.Id == Channel.Id);
                Globals.Config.Channels[index] = new ChannelConfig
                {
                    Id = Channel.Id, Name = Channel.Name, Platform = Channel.Platform, Url = Channel.Url,
                    Quality = disabled ? Channel.Quality : "HD", Cookies = Channel.Cookies, Enable = !disabled
                };
            }
        }
        public async ValueTask DisposeAsync()
        {
            // Sentinels are deliberately not disposable live sessions. Do not hide or
            // remove an actual late-created session if a future implementation regresses.
            foreach (var sentinel in _sentinels)
                GetSessions(Service).TryRemove(new KeyValuePair<string, StreamingSession>(Channel.Id, sentinel));
            try
            {
                await Service.StopAsync(CancellationToken.None).WaitAsync(TestTimeout);
            }
            finally
            {
                Extractor.Complete();
                try
                {
                    if (_start != null) await _start.WaitAsync(TestTimeout);
                }
                finally
                {
                    try { await Service.StopAndCleanChannelAsync(Channel.Id).WaitAsync(TestTimeout); }
                    finally
                    {
                        Service.Dispose();
                        Extractor.Dispose();
                        Globals.Extractors.TryRemove(Channel.Id, out _);
                        Globals.Metrics.TryRemove(Channel.Id, out _);
                        Globals.M3u8Cache.TryRemove(Channel.Id, out _);
                        Globals.LastClientAccessTime.TryRemove(Channel.Id, out _);
                        if (Globals.HuyaRefreshLocks.TryRemove(Channel.Id, out var refreshLock)) refreshLock.Dispose();
                        lock (Globals.ConfigLock)
                        {
                            if (_previousStreamingMode != null) Globals.Config.StreamingMode = _previousStreamingMode;
                            Globals.Config.Channels.RemoveAll(item => item.Id == Channel.Id);
                        }
                        lock (Globals.StatusLock) Globals.ChannelStatuses.RemoveAll(item => item.Id == Channel.Id);
                        Globals.StreamManager = _previousStreamManager;
                        if (Directory.Exists(ChannelDirectory)) Directory.Delete(ChannelDirectory, recursive: true);
                    }
                }
            }
        }
    }
}
