namespace LiveStreamGateway.Tests;

[Collection("StreamManager shutdown globals")]
public sealed class ChannelProbeScheduleTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, 300, 900, 1800)]
    [InlineData(false, 60, 120, 300)]
    public void ConsecutiveYouTubeErrorsBackOffUntilTheCap(bool accessFailure, int first, int second, int third)
    {
        var schedule = new ChannelProbeSchedule();
        var channel = new ChannelConfig { Id = "A", Platform = "youtube" };
        var time = Now;
        foreach (var seconds in new[] { first, second, third, third })
        {
            schedule.Record(channel, ChannelState.Error, time, accessFailure);
            Assert.True(schedule.IsWaiting(channel.Id, time.AddSeconds(seconds).AddTicks(-1)));
            time = time.AddSeconds(seconds);
            Assert.False(schedule.IsWaiting(channel.Id, time));
        }
    }

    [Fact]
    public void YouTubeOfflineJitterAndEndedDeadlineAreIndependentOfPreviousErrors()
    {
        var schedule = new ChannelProbeSchedule();
        var channel = new ChannelConfig { Id = "A", Platform = "youtube" };
        schedule.Record(channel, ChannelState.Error, Now, accessFailure: true);
        schedule.Record(channel, ChannelState.Offline, Now);
        Assert.True(schedule.IsWaiting(channel.Id, Now.AddSeconds(120).AddTicks(-1)));
        Assert.False(schedule.IsWaiting(channel.Id, Now.AddSeconds(180)));
        schedule.Record(channel, ChannelState.Error, Now, accessFailure: true);
        Assert.False(schedule.IsWaiting(channel.Id, Now.AddMinutes(5)));
        schedule.Record(channel, ChannelState.Ended, Now);
        Assert.True(schedule.IsWaiting(channel.Id, Now.AddHours(6).AddTicks(-1)));
        Assert.False(schedule.IsWaiting(channel.Id, Now.AddHours(6)));
    }

    [Fact]
    public void ReadyAndStreamingClearErrorCountsButStartingAloneDoesNot()
    {
        var schedule = new ChannelProbeSchedule();
        var channel = new ChannelConfig { Id = "A", Platform = "youtube" };
        schedule.Record(channel, ChannelState.Error, Now, accessFailure: true);
        schedule.Record(channel, ChannelState.Starting, Now);
        schedule.Record(channel, ChannelState.Error, Now, accessFailure: true);
        Assert.True(schedule.IsWaiting(channel.Id, Now.AddMinutes(5)));
        schedule.ClearFailures(channel.Id);
        schedule.Record(channel, ChannelState.Error, Now, accessFailure: true);
        Assert.False(schedule.IsWaiting(channel.Id, Now.AddMinutes(5)));
        schedule.Record(channel, ChannelState.Ready, Now);
        schedule.Record(channel, ChannelState.Error, Now, accessFailure: true);
        Assert.False(schedule.IsWaiting(channel.Id, Now.AddMinutes(5)));
    }

    [Theory]
    [InlineData("huya")]
    [InlineData("bilibili")]
    [InlineData("douyu")]
    public void OtherPlatformsKeepThirtySecondsForBothOfflineAndErrors(string platform)
    {
        var schedule = new ChannelProbeSchedule();
        var channel = new ChannelConfig { Id = "live", Platform = platform };
        foreach (var state in new[] { ChannelState.Offline, ChannelState.Ready, ChannelState.Error, ChannelState.Error })
        {
            schedule.Record(channel, state, Now, accessFailure: true);
            Assert.True(schedule.IsWaiting(channel.Id, Now.AddSeconds(30).AddTicks(-1)));
            Assert.False(schedule.IsWaiting(channel.Id, Now.AddSeconds(30)));
        }
    }

    [Fact]
    public async Task ConfigAndCookieSavesImmediatelyReopenTheAppropriateProbeWindows()
    {
        var previousManager = Globals.StreamManager;
        await using var manager = new StreamManagerService();
        // Invalid local test inputs produce an extractor error without starting yt-dlp or making network requests.
        var channels = new[] { NewTestChannel(), NewTestChannel() };
        lock (Globals.ConfigLock) Globals.Config.Channels.AddRange(channels);
        async Task AssertProbeCount(ChannelConfig channel, int expected)
        {
            Assert.False(await manager.EnsureChannelStreamingAsync(channel.Id, TestContext.Current.CancellationToken));
            Assert.Equal(expected, Globals.Metrics[channel.Id].ProbeCount);
        }
        try
        {
            foreach (var channel in channels)
            {
                await AssertProbeCount(channel, 1);
                await AssertProbeCount(channel, 1);
            }
            const string sensitiveMarker = "synthetic-untrusted-stderr";
            manager.ReportSourceError(channels[0], $"解析失败: YouTube Bot Check：{sensitiveMarker}", incrementRetry: true);
            Assert.Equal("需要人机验证", Globals.ChannelStatuses.Single(s => s.Id == channels[0].Id).Message);
            string logPath = Path.Combine(Globals.HLS_FULL_PATH, channels[0].Id, "lifecycle.log");
            string log = await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken);
            Assert.Contains("category=youtube-bot-check", log);
            Assert.DoesNotContain(sensitiveMarker, log);

            await manager.ApplyEditedSourceAsync(channels[0].Id, reopen: false);
            Assert.Equal(0, Globals.ChannelStatuses.Single(s => s.Id == channels[0].Id).RetryCount);
            await AssertProbeCount(channels[0], 2);
            await AssertProbeCount(channels[1], 1);
            await manager.ReloadYouTubeChannelsAsync(reopen: false);
            await AssertProbeCount(channels[0], 3);
            await AssertProbeCount(channels[1], 2);
        }
        finally
        {
            lock (Globals.ConfigLock) Globals.Config.Channels.RemoveAll(channels.Contains);
            foreach (var channel in channels)
            {
                await manager.StopAndCleanChannelAsync(channel.Id);
                lock (Globals.StatusLock) Globals.ChannelStatuses.RemoveAll(s => s.Id == channel.Id);
                Globals.Metrics.TryRemove(channel.Id, out _);
            }
            Globals.StreamManager = previousManager;
        }
    }

    private static ChannelConfig NewTestChannel() =>
        new() { Id = "yt-backoff-test-" + Guid.NewGuid().ToString("N"), Platform = "youtube" };

    [Fact]
    public async Task CancelledYouTubeStartDoesNotCountAsAnUpstreamErrorOrDelayAnotherViewer()
    {
        var previousManager = Globals.StreamManager;
        await using var manager = new StreamManagerService();
        var channel = NewTestChannel();
        var status = new ChannelStatus { Id = channel.Id, State = ChannelState.Starting };
        lock (Globals.ConfigLock) Globals.Config.Channels.Add(channel);
        lock (Globals.StatusLock) Globals.ChannelStatuses.Add(status);
        try
        {
            await manager.StartSingleChannelCoreAsync(channel, status, new CancellationToken(canceled: true));
            Assert.Equal(ChannelState.Checking, status.State);
            Assert.Equal(0, status.RetryCount);
            var metrics = Globals.Metrics[channel.Id];
            Assert.Equal(0, metrics.ProbeCount);
            Assert.Equal(0, metrics.ErrorCount);
            Assert.False(await manager.EnsureChannelStreamingAsync(channel.Id, TestContext.Current.CancellationToken));
            Assert.Equal(1, metrics.ProbeCount);
            Assert.Equal(1, metrics.ErrorCount);
        }
        finally
        {
            lock (Globals.ConfigLock) Globals.Config.Channels.Remove(channel);
            lock (Globals.StatusLock) Globals.ChannelStatuses.Remove(status);
            await manager.StopAndCleanChannelAsync(channel.Id);
            Globals.Metrics.TryRemove(channel.Id, out _);
            Globals.StreamManager = previousManager;
        }
    }
}
