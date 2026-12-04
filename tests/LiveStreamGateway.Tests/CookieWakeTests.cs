using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

public sealed partial class HuyaRecoveryIntegrationTests
{
    [Fact]
    public async Task SleepingPlatformFirstViewersShareOneCookieCheckWithoutDelayingPlayback()
    {
        const string platform = "bilibili";
        using var profile = new CookieProfileScope(platform, "fixture-cookie");
        var checkedStatus = new PlatformCookieStatus { Platform = platform, Configured = true, IsValid = true };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<PlatformCookieStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        Task<PlatformCookieStatus> Verify(string _, string? cookie)
        {
            Interlocked.Increment(ref checks);
            entered.TrySetResult();
            return result.Task;
        }

        await using var first = new RecoveryTestScope(verifyCookie: Verify);
        await using var second = new RecoveryTestScope(verifyCookie: Verify);
        var token = TestContext.Current.CancellationToken;
        foreach (var viewer in new[] { first, second })
        {
            viewer.Channel.Platform = platform;
            viewer.Channel.AutoSleep = true;
            Globals.UpdateState(viewer.Channel.Id, ChannelState.Sleeping);
            await viewer.Service.HandleDemandAsync(viewer.Channel, ChannelState.Sleeping, false, 300, token);
            viewer.Extractor.ReportOffline();
        }
        await (Task)PrivateMethod("CheckActivePlatformCookiesAsync").Invoke(first.Service, null)!;
        Assert.Equal(0, checks);
        Assert.False(Globals.PlatformCookieStatuses.ContainsKey(platform));
        try
        {
            var playlists = await Task.WhenAll(first.Service.OpenPlaybackAsync(first.Channel.Id, true, token),
                second.Service.OpenPlaybackAsync(second.Channel.Id, true, token)).WaitAsync(TestTimeout, token);
            Assert.All(playlists, playlist => Assert.Contains("waiting-", playlist));
            await entered.Task.WaitAsync(TestTimeout, token);
            Assert.False(Globals.PlatformCookieStatuses.ContainsKey(platform));
            // A manual or scheduled verification running alongside the wake shares the same result.
            var manual = Globals.StartPlatformCookieCheck(platform, onWake: false, Verify)!;
            result.SetResult(checkedStatus);
            Assert.Same(checkedStatus, await manual.WaitAsync(TestTimeout, token));
            Assert.Same(checkedStatus, Globals.PlatformCookieStatuses[platform]);
            Assert.Null(Globals.StartPlatformCookieCheck(platform, onWake: true, Verify));
            Assert.Equal(1, checks);
        }
        finally { result.TrySetResult(checkedStatus); }
    }

    [Theory]
    [InlineData("bilibili", "", false)]
    [InlineData("huya", "fixture-cookie", true)]
    [InlineData("youtube", "fixture-cookie", false)]
    public async Task WakeSkipsAbsentCookiesCheckedPlatformsAndYouTube(string platform, string cookie, bool alreadyChecked)
    {
        using var profile = new CookieProfileScope(platform, cookie);
        if (alreadyChecked) Globals.PlatformCookieStatuses[platform] = new() { Configured = true };
        int checks = 0;
        Task<PlatformCookieStatus> Verify(string _, string? __)
        {
            Interlocked.Increment(ref checks);
            return Task.FromResult(new PlatformCookieStatus());
        }
        await using var scope = new RecoveryTestScope(verifyCookie: Verify,
            resolveYouTube: (_, _) => Task.FromException<YouTubeLiveSource>(new Exception("Not Live")));
        scope.Channel.Platform = platform;
        scope.Channel.AutoSleep = true;
        scope.Extractor.ReportOffline();
        Globals.UpdateState(scope.Channel.Id, ChannelState.Sleeping);
        Assert.Contains("waiting-", await scope.Service.OpenPlaybackAsync(scope.Channel.Id, true,
            TestContext.Current.CancellationToken));
        Assert.Null(Globals.StartPlatformCookieCheck(platform, onWake: true, Verify));
        Assert.Equal(0, checks);
    }

    [Fact]
    public async Task LateCheckCannotOverwriteStatusAfterCookieReplacement()
    {
        const string platform = "bilibili";
        using var profile = new CookieProfileScope(platform, "old-fixture");
        var oldResult = new TaskCompletionSource<PlatformCookieStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = Globals.StartPlatformCookieCheck(platform, onWake: true, (_, _) => oldResult.Task)!;
        try
        {
            lock (Globals.ConfigLock) Globals.Config.CookieProfiles[platform] = "new-fixture";
            var current = new PlatformCookieStatus { Platform = platform, Configured = true, IsValid = true };
            await Globals.StartPlatformCookieCheck(platform, onWake: false, (_, _) => Task.FromResult(current))!;
            oldResult.SetResult(new PlatformCookieStatus { Configured = true, IsValid = false });
            await old;
            Assert.Same(current, Globals.PlatformCookieStatuses[platform]);
        }
        finally { oldResult.TrySetResult(new()); }
    }

    private sealed class CookieProfileScope : IDisposable
    {
        private readonly string _platform;
        private readonly string? _previousCookie;
        private readonly PlatformCookieStatus? _previousStatus;

        internal CookieProfileScope(string platform, string cookie)
        {
            _platform = platform;
            lock (Globals.ConfigLock)
            {
                Globals.Config.CookieProfiles.TryGetValue(platform, out _previousCookie);
                Globals.PlatformCookieStatuses.TryRemove(platform, out _previousStatus);
                Globals.Config.CookieProfiles[platform] = cookie;
            }
        }

        public void Dispose()
        {
            lock (Globals.ConfigLock)
            {
                if (_previousCookie == null) Globals.Config.CookieProfiles.Remove(_platform);
                else Globals.Config.CookieProfiles[_platform] = _previousCookie;
                if (_previousStatus == null) Globals.PlatformCookieStatuses.TryRemove(_platform, out _);
                else Globals.PlatformCookieStatuses[_platform] = _previousStatus;
            }
        }
    }
}
