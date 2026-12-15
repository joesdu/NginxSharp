using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Modules.Proxy;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class ProxyCacheTests(TestContext testContext)
{
    [TestMethod]
    [DataRow("proxy_cache unknown;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m levels=3;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m min_free=1m;")]
    [DataRow("proxy_cache_use_stale sometimes;")]
    [DataRow("proxy_cache_use_stale off error;")]
    [DataRow("proxy_cache_revalidate on; proxy_cache_revalidate off;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m max_size=0;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m inactive=0;")]
    [DataRow("proxy_cache_path cache keys_zone=z:1m; proxy_cache_path other keys_zone=z:1m;")]
    [DataRow("proxy_cache_valid any 1m;")]
    [DataRow("proxy_cache_valid 404 1m;")]
    [DataRow("proxy_cache_bypass $unknown;")]
    [DataRow("proxy_cache_lock maybe;")]
    [DataRow("proxy_cache_lock on; proxy_cache_lock off;")]
    [DataRow("proxy_cache_lock_timeout 1s; proxy_cache_lock_timeout 2s;")]
    [DataRow("proxy_cache_lock_timeout -1;")]
    [DataRow("proxy_cache_lock_timeout 2147483648ms;")]
    public void RejectsUnsupportedCacheSettings(string directives)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($"events {{}} http {{ {directives} server {{ listen 8080; }} }}", dir));
    }

    [TestMethod]
    public async Task LockWaitersDoNotReleaseTheOwnerOrLeakZoneCapacity()
    {
        CancellationToken token = testContext.CancellationToken;
        var zone = new ProxyCacheZone(256, 4096, TimeSpan.FromMinutes(1));
        Assert.IsTrue(await zone.TryLockAsync("a", TimeSpan.Zero, token));
        Assert.IsFalse(await zone.TryLockAsync("b", TimeSpan.Zero, token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<bool> waiter = zone.TryLockAsync("a", TimeSpan.FromSeconds(5), cancelled.Token).AsTask();
        await cancelled.CancelAsync();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => waiter);
        Assert.IsFalse(await zone.TryLockAsync("a", TimeSpan.FromMilliseconds(10), token));
        zone.Unlock("a");
        Assert.IsTrue(await zone.TryLockAsync("b", TimeSpan.Zero, token));
        zone.Unlock("b");
    }

    [TestMethod]
    public void EvictsLeastRecentlyUsedAndNeverReturnsExpiredEntries()
    {
        var zone = new ProxyCacheZone(4096, 200, TimeSpan.FromMinutes(1));
        var entry = new CachedResponse([], DateTime.UtcNow, TimeSpan.FromMinutes(1), 100) { Body = new byte[100], BodyLength = 100 };
        zone.Store("a", entry);
        zone.Store("b", entry);
        Assert.AreSame(entry, zone.Get("a"));
        zone.Store("c", entry);
        Assert.IsNull(zone.Get("b"));
        Assert.AreSame(entry, zone.Get("a"));
        zone.Store("expired", entry with { Created = DateTime.UtcNow.AddMinutes(-2) });
        Assert.IsNull(zone.Get("expired"));
        Assert.IsFalse(zone.Reserve(201));
    }

    [TestMethod]
    [DataRow("public", "HIT", "first")]
    [DataRow("private", "MISS", "other")]
    [DataRow("error", "MISS", "other")]
    [DataRow("cancel", "MISS", "other")]
    [DataRow("timeout", "MISS", "first")]
    public async Task ConcurrentMissesOnlyReuseAdmittedResponses(string scenario, string waiterStatus, string cachedBody)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken token = deadline.Token;
        int back = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{back}");
        await using WebApplication app = builder.Build();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        app.Run(async http =>
        {
            bool first = Interlocked.Increment(ref calls) == 1;
            if (first)
            {
                started.SetResult();
                await resume.Task.WaitAsync(http.RequestAborted);
                if (scenario == "private")
                {
                    http.Response.Headers.CacheControl = "private";
                }
                else if (scenario == "error")
                {
                    http.Response.StatusCode = 503;
                }
            }

            http.Response.ContentLength = 5;
            await http.Response.WriteAsync(first ? "first" : "other", http.RequestAborted);
        });
        await app.StartAsync(token);

        using var dir = new TempDir();
        string timeout = scenario == "timeout" ? "proxy_cache_lock_timeout 25ms;" : "";
        await using RuntimeConfig config = TestConfig.Compile($$"""
            events {} http {
                proxy_cache_path cache keys_zone=z:1m;
                proxy_cache_lock on;
                server { listen 8080; proxy_cache z; proxy_cache_valid 1m;
                    location / { {{timeout}} proxy_pass http://127.0.0.1:{{back}}; }
                }
            }
            """, dir);
        ServerConfig server = config.Http!.Servers[0];
        LocationConfig location = server.Locations.Find("/").Location!;

        // Enter the handler directly so the waiter is queued before releasing the upstream.
        async Task<(string? Status, string Body)> GetAsync(CancellationToken aborted)
        {
            using var body = new MemoryStream();
            var http = new DefaultHttpContext { RequestAborted = aborted };
            http.Request.Method = "GET";
            http.Request.Path = "/";
            http.Request.Scheme = "http";
            http.Request.Host = new HostString("localhost");
            http.Response.Body = body;
            var ctx = new RequestContext(http, config) { Method = "GET", Server = server, Location = location };
            _ = await ProxyCacheHandler.HandleAsync(ctx, location.Proxy!);
            return (ctx.GetVariable("upstream_cache_status"), System.Text.Encoding.UTF8.GetString(body.ToArray()));
        }

        using var ownerAbort = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<(string? Status, string Body)> owner = GetAsync(ownerAbort.Token);
        await started.Task.WaitAsync(token);
        Task<(string? Status, string Body)> waiter = GetAsync(token);
        try
        {
            if (scenario == "cancel")
            {
                await ownerAbort.CancelAsync();
                _ = await owner.WaitAsync(token);
            }
            else if (scenario == "timeout")
            {
                _ = await waiter.WaitAsync(token);
            }
        }
        finally
        {
            _ = resume.TrySetResult();
        }

        Assert.AreEqual(("MISS", scenario == "cancel" ? "" : "first"), await owner);
        Assert.AreEqual((waiterStatus, waiterStatus == "HIT" ? "first" : "other"), await waiter);
        Assert.AreEqual(("HIT", cachedBody), await GetAsync(token));
        Assert.AreEqual(waiterStatus == "HIT" ? 1 : 2, calls);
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
