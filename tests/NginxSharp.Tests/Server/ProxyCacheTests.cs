using System.Diagnostics;
using NginxSharp.Configuration;
using NginxSharp.Server.Modules.Proxy;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class ProxyCacheTests(TestContext testContext)
{
    [TestMethod]
    [DataRow("proxy_cache unknown;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m levels=1:2;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m max_size=0;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m inactive=0;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m; proxy_cache_path other keys_zone=z:1m;")]
    [DataRow("proxy_cache_valid any 1m;")]
    [DataRow("proxy_cache_valid 404 1m;")]
    [DataRow("proxy_cache_bypass $unknown;")]
    public void RejectsUnsupportedCacheSettings(string directives)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($"events {{}} http {{ {directives} server {{ listen 8080; }} }}", dir));
    }

    [TestMethod]
    public void EvictsLeastRecentlyUsedAndNeverReturnsExpiredEntries()
    {
        var zone = new ProxyCacheZone(4096, 200, TimeSpan.FromMinutes(1));
        var entry = new CachedResponse(new byte[100], [], Stopwatch.GetTimestamp(), TimeSpan.FromMinutes(1), 100);
        zone.Store("a", entry);
        zone.Store("b", entry);
        Assert.AreSame(entry, zone.Get("a"));
        zone.Store("c", entry);
        Assert.IsNull(zone.Get("b"));
        Assert.AreSame(entry, zone.Get("a"));
        zone.Store("expired", entry with { Started = Stopwatch.GetTimestamp() - 120 * Stopwatch.Frequency });
        Assert.IsNull(zone.Get("expired"));
        Assert.IsFalse(zone.Reserve(201));
    }

    [TestMethod]
    public async Task CachesCompletePublicGetsOnlyAndReappliesResponseFilters()
    {
        CancellationToken token = testContext.CancellationToken;
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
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
        using HttpClient client = RunningServer.Client(front);
        using HttpResponseMessage first = await client.GetAsync("/asset", token);
        string body = await first.Content.ReadAsStringAsync(token);
        Assert.AreEqual("MISS", Assert.ContainsSingle(first.Headers.GetValues("X-Cache")));
        using HttpResponseMessage hit = await client.GetAsync("/asset", token);
        Assert.AreEqual(body, await hit.Content.ReadAsStringAsync(token));
        Assert.AreEqual("HIT", Assert.ContainsSingle(hit.Headers.GetValues("X-Cache")));
        Assert.AreNotEqual(Assert.ContainsSingle(first.Headers.GetValues("X-Id")), Assert.ContainsSingle(hit.Headers.GetValues("X-Id")));
        Assert.AreNotEqual(body, await client.GetStringAsync("/asset?v=2", token));
        foreach (string path in (string[])["/off", "/stream", "/key", "/asset?skip=1", "/private", "/vary", "/cookie", "/no"])
        {
            Assert.AreNotEqual(await client.GetStringAsync(path, token), await client.GetStringAsync(path, token));
        }

        foreach (string header in (string[])["Cookie", "Authorization", "Range", "If-None-Match", "Cache-Control"])
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/asset");
            _ = request.Headers.TryAddWithoutValidation(header, "test");
            using HttpResponseMessage response = await client.SendAsync(request, token);
            Assert.AreEqual("BYPASS", Assert.ContainsSingle(response.Headers.GetValues("X-Cache")));
        }

        using HttpResponseMessage post = await client.PostAsync("/asset", null, token);
        Assert.AreEqual("BYPASS", Assert.ContainsSingle(post.Headers.GetValues("X-Cache")));
    }
}
