using System.Text.Json.Nodes;

namespace LiveStreamGateway.Tests;

public class OfflineClassificationTests
{
    [Theory]
    [InlineData("""{"status":200,"data":{"realLiveStatus":"OFF"}}""", true)]
    [InlineData("""{"status":200,"data":{"realLiveStatus":"UNKNOWN"}}""", false)]
    [InlineData("""{"status":200,"data":{}}""", false)]
    [InlineData("""{"status":503,"data":{"realLiveStatus":"OFF"}}""", false)]
    [InlineData("""{"data":{"realLiveStatus":"OFF"}}""", false)]
    public void HuyaOnlyEndsPlaybackOnExplicitOfflineSuccess(string body, bool offline)
    {
        var error = Assert.ThrowsAny<Exception>(() => HuyaExtractor.EnsureLiveProfile(JsonNode.Parse(body)));
        Assert.Equal(offline, StreamManagerService.IsOfflineResult($"解析失败: {error.Message}"));
    }

    [Fact]
    public void HuyaConfirmedOnlineContinuesResolvingStream()
    {
        HuyaExtractor.EnsureLiveProfile(JsonNode.Parse("""{"status":200,"data":{"realLiveStatus":"ON"}}"""));
    }

    [Theory]
    [InlineData("""{"code":0,"data":{"live_status":0}}""", true)]
    [InlineData("""{"code":0,"data":{"live_status":1}}""", false)]
    [InlineData("""{"code":0,"data":{}}""", false)]
    [InlineData("""{"data":{"live_status":0}}""", false)]
    [InlineData("""{"code":-500,"data":{"live_status":0}}""", false)]
    [InlineData("""{"code":-101,"data":{"live_status":0}}""", false)]
    public void BilibiliRoomAndPlayApisNeedExplicitOfflineSuccess(string body, bool offline)
    {
        var response = JsonNode.Parse(body);
        Assert.Equal(offline, BilibiliExtractor.IsConfirmedOffline(response));
        var error = Assert.ThrowsAny<Exception>(() => BilibiliExtractor.ExtractPlayUrl(response));
        Assert.Equal(offline, StreamManagerService.IsOfflineResult($"解析失败: {error.Message}"));
    }

    [Fact]
    public void BilibiliValidStreamWithoutOptionalLiveFlagRemainsPlayable()
    {
        var response = JsonNode.Parse("""
            {"code":0,"data":{"playurl_info":{"playurl":{"stream":[{"format":[{"codec":[
              {"base_url":"/live.flv","url_info":[{"host":"https://edge.invalid","extra":"?q=1"}]}
            ]}]}]}}}}
            """);
        Assert.Equal("https://edge.invalid/live.flv?q=1", BilibiliExtractor.ExtractPlayUrl(response));
    }

    [Theory]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"error":0,"data":{}}""")]
    public void IncompleteDouyuMetadataAlsoKeepsPlaybackRetrying(string body)
    {
        var error = Assert.ThrowsAny<Exception>(() => DouyuExtractor.ExtractStreamUrlOrThrow(JsonNode.Parse(body), "1"));
        Assert.False(StreamManagerService.IsOfflineResult($"解析失败: {error.Message}"));
    }
}
