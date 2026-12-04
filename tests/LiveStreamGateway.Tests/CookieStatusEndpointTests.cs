using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace LiveStreamGateway.Tests;

public class CookieStatusEndpointTests
{
    [Fact]
    public async Task StatusReportsConfiguredSleepingPlatformAsUncheckedAfterStartup()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("gateway-cookie-status-");
        try
        {
            // Exercise the published HTTP contract with a fresh configuration and no upstream calls.
            foreach (var extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            {
                string name = "LiveStreamGateway" + extension;
                File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(directory.FullName, name));
            }
            string password = Guid.NewGuid().ToString("N");
            var config = new AppConfig
            {
                AdminPasswordHash = AdminAuthService.HashPassword(password),
                CookieProfiles = { ["bilibili"] = "test_cookie=fixture" },
                Channels = [new() { Id = "bilibili_35", Platform = "bilibili", Enable = true, AutoSleep = true }]
            };
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "config.json"), JsonSerializer.Serialize(config), ct);
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory.FullName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardInput = true,
                ArgumentList = { "LiveStreamGateway.dll", "--preferHostingUrls", "true", "--urls", "http://127.0.0.1:0" }
            };
            start.Environment["DOTNET_ENVIRONMENT"] = "Production";
            start.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
            using var process = Process.Start(start)!;
            try
            {
                const string listening = "Now listening on: ";
                string? line;
                do { line = (await process.StandardOutput.ReadLineAsync(ct))?.Trim(); }
                while (line != null && !line.StartsWith(listening, StringComparison.Ordinal));
                Assert.NotNull(line);
                var address = new Uri(line[listening.Length..]);
                Assert.Equal("127.0.0.1", address.Host);
                Assert.NotEqual(Globals.HTTP_PORT, address.Port);
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
                using var login = await client.PostAsJsonAsync("/api/auth/login", new { password }, ct);
                login.EnsureSuccessStatusCode();
                using var data = await client.GetFromJsonAsync<JsonDocument>("/api/status", ct);
                var channel = Assert.Single(data!.RootElement.GetProperty("channels").EnumerateArray());
                Assert.Equal("Sleeping", channel.GetProperty("channelState").GetString());
                Assert.True(channel.GetProperty("isCookieConfigured").GetBoolean());
                Assert.False(channel.GetProperty("isCookieChecked").GetBoolean());
                Assert.False(channel.GetProperty("isCookieValid").GetBoolean());
                Assert.False(channel.GetProperty("isCookieNetworkError").GetBoolean());
                Assert.False(data.RootElement.GetProperty("cookieStatuses").TryGetProperty("bilibili", out _));
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
