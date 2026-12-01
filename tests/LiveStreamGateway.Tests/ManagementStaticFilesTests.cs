using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace LiveStreamGateway.Tests;

public class ManagementStaticFilesTests
{
    [Fact]
    public async Task HtmlRevalidatesWithETagWhileScriptsKeepTheirCachePolicy()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("gateway-web-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "index.html"), "<p>dashboard</p>", ct);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "other.html"), "<p>other</p>", ct);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "app.js"), "// script", ct);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = root.FullName });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            await using var app = builder.Build();
            ManagementStaticFiles.Configure(app);
            await app.StartAsync(ct);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            foreach (var path in new[] { "/", "/index.html", "/other.html" })
            {
                using var html = await client.GetAsync(path, ct);
                Assert.Equal(HttpStatusCode.OK, html.StatusCode);
                Assert.Equal("text/html", html.Content.Headers.ContentType?.MediaType);
                Assert.Equal("no-cache", html.Headers.CacheControl?.ToString());
                Assert.NotNull(html.Content.Headers.LastModified);
                Assert.NotNull(html.Headers.ETag);

                using var conditional = new HttpRequestMessage(HttpMethod.Get, path);
                conditional.Headers.IfNoneMatch.Add(html.Headers.ETag);
                using var cached = await client.SendAsync(conditional, ct);
                Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
                Assert.Equal(html.Headers.ETag, cached.Headers.ETag);
                Assert.Equal("no-cache", cached.Headers.CacheControl?.ToString());
            }
            using var script = await client.GetAsync("/app.js", ct);
            Assert.Equal(HttpStatusCode.OK, script.StatusCode);
            Assert.Null(script.Headers.CacheControl);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
