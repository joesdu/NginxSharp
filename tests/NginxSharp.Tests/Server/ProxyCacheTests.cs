using System.Diagnostics;
using NginxSharp.Configuration;
using NginxSharp.Server.Modules.Proxy;

namespace NginxSharp.Tests.Server;

public class ProxyCacheTests
{
    [Theory]
    [InlineData("proxy_cache unknown;")]
    [InlineData("proxy_cache_path cache keys_zone=z:1m levels=1:2;")]
    [InlineData("proxy_cache_path cache keys_zone=z:1m max_size=0;")]
    [InlineData("proxy_cache_path cache keys_zone=z:1m inactive=0;")]
    [InlineData("proxy_cache_path cache keys_zone=z:1m; proxy_cache_path other keys_zone=z:1m;")]
    [InlineData("proxy_cache_valid any 1m;")]
    [InlineData("proxy_cache_valid 404 1m;")]
    [InlineData("proxy_cache_bypass $unknown;")]
    public void RejectsUnsupportedCacheSettings(string directives)
    {
        using var dir = new TempDir();
        Assert.Throws<ConfigException>(() => TestConfig.Compile($"events {{}} http {{ {directives} server {{ listen 8080; }} }}", dir));
    }

    [Fact]
    public void EvictsLeastRecentlyUsedAndNeverReturnsExpiredEntries()
    {
        var zone = new ProxyCacheZone(4096, 200, TimeSpan.FromMinutes(1));
        var entry = new CachedResponse(new byte[100], [], Stopwatch.GetTimestamp(), TimeSpan.FromMinutes(1), 100);
        zone.Store("a", entry);
        zone.Store("b", entry);
        Assert.Same(entry, zone.Get("a"));
        zone.Store("c", entry);
        Assert.Null(zone.Get("b"));
        Assert.Same(entry, zone.Get("a"));
        zone.Store("expired", entry with { Started = Stopwatch.GetTimestamp() - 120 * Stopwatch.Frequency });
        Assert.Null(zone.Get("expired"));
        Assert.False(zone.Reserve(201));
    }

    [Fact]
    public async Task CachesCompletePublicGetsOnlyAndReappliesResponseFilters()
    {
        var token = TestContext.Current.CancellationToken;
        var front = TestConfig.FreePort();
        var back = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                proxy_cache_path cache keys_zone=assets:1m max_size=2m inactive=5m;
                server {
                    listen 127.0.0.1:{{front}};
                    proxy_cache assets;
                    proxy_cache_valid 200 1m;
                    proxy_cache_key fixed;
                    proxy_cache_bypass $arg_skip;
                    proxy_no_cache $upstream_http_x_skip;
                    add_header X-Cache $upstream_cache_status;
                    add_header X-Id $request_id;
                    location /off { proxy_cache off; proxy_pass http://127.0.0.1:{{back}}; }
                    location /stream { proxy_buffering off; proxy_pass http://127.0.0.1:{{back}}; }
                    location /key { proxy_cache_key $request_id; proxy_pass http://127.0.0.1:{{back}}; }
                    location / { proxy_hide_header Set-Cookie; proxy_pass http://127.0.0.1:{{back}}; }
                }
                server {
                    listen 127.0.0.1:{{back}};
                    location /private { add_header Cache-Control private; return 200 $request_id; }
                    location /vary { add_header Vary Origin; return 200 $request_id; }
                    location /cookie { add_header Set-Cookie a=b; return 200 $request_id; }
                    location /no { add_header X-Skip 1; return 200 $request_id; }
                    location / { return 200 $request_id; }
                }
            }
            """);
        using var client = RunningServer.Client(front);
        using var first = await client.GetAsync("/asset", token);
        var body = await first.Content.ReadAsStringAsync(token);
        Assert.Equal("MISS", Assert.Single(first.Headers.GetValues("X-Cache")));
        using var hit = await client.GetAsync("/asset", token);
        Assert.Equal(body, await hit.Content.ReadAsStringAsync(token));
        Assert.Equal("HIT", Assert.Single(hit.Headers.GetValues("X-Cache")));
        Assert.NotEqual(Assert.Single(first.Headers.GetValues("X-Id")), Assert.Single(hit.Headers.GetValues("X-Id")));
        Assert.NotEqual(body, await client.GetStringAsync("/asset?v=2", token));
        foreach (var path in (string[])["/off", "/stream", "/key", "/asset?skip=1", "/private", "/vary", "/cookie", "/no"])
        {
            Assert.NotEqual(await client.GetStringAsync(path, token), await client.GetStringAsync(path, token));
        }

        foreach (var header in (string[])["Cookie", "Authorization", "Range", "If-None-Match", "Cache-Control"])
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/asset");
            request.Headers.TryAddWithoutValidation(header, "test");
            using var response = await client.SendAsync(request, token);
            Assert.Equal("BYPASS", Assert.Single(response.Headers.GetValues("X-Cache")));
        }

        using var post = await client.PostAsync("/asset", null, token);
        Assert.Equal("BYPASS", Assert.Single(post.Headers.GetValues("X-Cache")));
    }
}
