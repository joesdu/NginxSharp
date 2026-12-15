using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http;
using NginxSharp.Configuration;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class RateLimitTests(TestContext testContext)
{
    private static RateZone Zone(string name, int rate = 1, long size = 32768) => new(name, ComplexValue.Parse("$binary_remote_addr", new VariableRegistry()), size, rate, 1000);

    private static RateLimitSettings Limits(params RateRule[] rules) => new(rules, 503, false, DiagnosticLevel.Error);

    [TestMethod]
    public void BurstDrainsAndRejectedRequestsDoNotConsumeOtherZones()
    {
        RateZone slow = Zone("slow");
        RateZone fast = Zone("fast", 2);
        RateLimitSettings limits = Limits(new RateRule(fast, 3, 0), new RateRule(slow, 2, 1));
        Assert.AreEqual(0, limits.Reserve(["a", "b"], 0).Wait);
        Assert.AreEqual(500, limits.Reserve(["a", "b"], 0).Wait);
        Assert.AreEqual(900, limits.Reserve(["a", "b"], 100).Wait);
        Assert.AreEqual(-1, limits.Reserve(["new", "b"], 200).Wait);
        Assert.AreEqual(0, limits.Reserve(["new", ""], 200).Wait);
        Assert.AreEqual(0, limits.Reserve(["a", "b"], 3000).Wait);
    }

    [TestMethod]
    public void ConcurrentBurstIsBoundedAndLeastRecentlyUsedKeysAreEvicted()
    {
        RateLimitSettings limits = Limits(new RateRule(Zone("small", size: 260), 2, int.MaxValue));
        int passed = 0;
        _ = Parallel.For(0, 100, _ =>
        {
            if (limits.Reserve(["a"], 0).Wait == 0)
            {
                _ = Interlocked.Increment(ref passed);
            }
        });
        Assert.AreEqual(3, passed);
        Assert.AreEqual(0, limits.Reserve(["b"], 0).Wait);
        Assert.AreEqual(0, limits.Reserve(["c"], 0).Wait);
        Assert.AreEqual(0, limits.Reserve(["a"], 0).Wait);
    }

    [TestMethod]
    [DataRow("limit_req zone=unknown;")]
    [DataRow("limit_req zone=z; limit_req zone=z;")]
    [DataRow("limit_req zone=z burst=0;")]
    [DataRow("limit_req zone=z delay=1 nodelay;")]
    [DataRow("limit_req_status 399;")]
    [DataRow("limit_req_log_level crit;")]
    [DataRow("limit_req_zone $uri zone=other:32k rate=0r/m;")]
    [DataRow("limit_req_zone $uri zone=z:32k rate=2r/s;")]
    public void InvalidLimitsFailCompilation(string directive)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($$"""events {} http { limit_req_zone $uri zone=z:32k rate=1r/s; {{directive}} server {} }""", dir));
    }

    [TestMethod]
    public void ConnectionZoneLimitsActiveRequestsAndReleasesCapacity()
    {
        var zone = new ConnectionZone("clients", ComplexValue.Literal("$binary_remote_addr"), 32768);
        lock (zone.Gate)
        {
            Assert.IsTrue(zone.CanAcquire("client", 1));
            zone.Acquire("client");
            Assert.IsFalse(zone.CanAcquire("client", 1));
            zone.Release("client");
            Assert.IsTrue(zone.CanAcquire("client", 1));
        }
    }

    [TestMethod]
    public async Task LimitRateThrottlesResponseBody()
    {
        int port = TestConfig.FreePort();
        string body = new('x', 4096);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server {
                listen 127.0.0.1:{{port}};
                limit_rate 2048;
                location / { return 200 "{{body}}"; }
            } }
            """);
        using HttpClient client = RunningServer.Client(port);
        Stopwatch timer = Stopwatch.StartNew();
        using HttpResponseMessage response = await client.GetAsync("/", testContext.CancellationToken);
        timer.Stop();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(body, await response.Content.ReadAsStringAsync(testContext.CancellationToken));
        Assert.IsTrue(timer.Elapsed >= TimeSpan.FromSeconds(1), $"response completed in {timer.Elapsed}");
    }

    [TestMethod]
    public async Task CompilesConnectionLimitPolicy()
    {
        using var dir = new TempDir();
        await using var config = TestConfig.Compile("""
            events {} http {
                limit_conn_zone $binary_remote_addr zone=clients:32k;
                limit_conn_status 429;
                server {
                    listen 127.0.0.1:8080;
                    limit_conn clients 1;
                    location / { return 200 ok; }
                }
            }
            """, dir);
        ConnectionLimitSettings? limits = config.Http!.Servers[0].DefaultLocation.ConnectionLimit;
        Assert.IsNotNull(limits);
        Assert.AreEqual(429, limits!.Status);
        var first = new RequestContext(new DefaultHttpContext(), config);
        var second = new RequestContext(new DefaultHttpContext(), config);
        Assert.IsTrue(limits.TryAcquire(first));
        Assert.IsFalse(limits.TryAcquire(second));
        first.ConnectionLease!.Dispose();
    }

    [TestMethod]
    public async Task ReloadKeepsDebtButUsesNewMapAndResetsChangedZones()
    {
        int port = TestConfig.FreePort();
        string Site(string key, int rate) => $$"""
            events {} http {
                map $uri $bucket { default {{key}}; }
                limit_req_zone $bucket zone=login:32k rate={{rate}}r/m;
                server { listen 127.0.0.1:{{port}}; limit_req zone=login; limit_req_status 429; deny all; }
            }
            """;
        await using RunningServer server = await RunningServer.StartAsync(Site("one", 1));
        using HttpClient client = RunningServer.Client(port);
        async Task Check(HttpStatusCode status)
        {
            using HttpResponseMessage response = await client.GetAsync("/", testContext.CancellationToken);
            Assert.AreEqual(status, response.StatusCode);
        }

        await Check(HttpStatusCode.Forbidden);
        Assert.IsNull(await server.Host.ReloadAsync());
        await Check(HttpStatusCode.TooManyRequests);
        _ = server.Dir.Write("conf/nginx.conf", Site("two", 1));
        Assert.IsNull(await server.Host.ReloadAsync());
        await Check(HttpStatusCode.Forbidden);
        _ = server.Dir.Write("conf/nginx.conf", Site("one", 1));
        Assert.IsNull(await server.Host.ReloadAsync());
        await Check(HttpStatusCode.TooManyRequests);
        _ = server.Dir.Write("conf/nginx.conf", Site("one", 0));
        Assert.IsNotNull(await server.Host.ReloadAsync());
        await Check(HttpStatusCode.TooManyRequests);
        _ = server.Dir.Write("conf/nginx.conf", Site("one", 2));
        Assert.IsNull(await server.Host.ReloadAsync());
        await Check(HttpStatusCode.Forbidden);
    }

    [TestMethod]
    public async Task ActiveConnectionSurvivesReloadAndReleasesIntoNewGeneration()
    {
        using var upstream = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http {
                limit_conn_zone $binary_remote_addr zone=ip:32k;
                server { listen 127.0.0.1:{{port}}; limit_conn ip 1; limit_conn_status 429;
                    location /hold { proxy_pass http://{{upstream.LocalEndpoint}}; }
                    location /check { deny all; }
                }
            }
            """);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using HttpClient client = RunningServer.Client(port);
        Task<HttpResponseMessage> pending = client.GetAsync("/hold", deadline.Token);
        using var back = await upstream.AcceptTcpClientAsync(deadline.Token);
        using var reader = new StreamReader(back.GetStream());
        while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
        Assert.IsNull(await server.Host.ReloadAsync());
        using HttpResponseMessage blocked = await client.GetAsync("/check", deadline.Token);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        await back.GetStream().WriteAsync("HTTP/1.0 204 No Content\r\n\r\n"u8.ToArray(), deadline.Token);
        using HttpResponseMessage held = await pending;
        Assert.AreEqual(HttpStatusCode.NoContent, held.StatusCode);
        using HttpResponseMessage released = await client.GetAsync("/check", deadline.Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, released.StatusCode);
    }

    [TestMethod]
    public async Task PreaccessInheritsRulesAndReportsDryRunWithoutBlocking()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                limit_req_zone $binary_remote_addr zone=ip:32k rate=1r/m;
                limit_req_zone $arg_key zone=query:32k rate=1r/m;
                limit_req zone=ip;
                limit_req_status 429;
                server {
                    listen 127.0.0.1:{{port}};
                    add_header X-Limit $limit_req_status always;
                    location /early { return 204; }
                    location /blocked { deny all; }
                    location /dry { limit_req zone=query burst=1; limit_req_dry_run on; deny all; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        async Task Check(string uri, HttpStatusCode code, string? expected)
        {
            using HttpResponseMessage response = await client.GetAsync(uri, testContext.CancellationToken);
            Assert.AreEqual(code, response.StatusCode);
            Assert.AreEqual(expected, response.Headers.TryGetValues("X-Limit", out IEnumerable<string>? values) ? Assert.ContainsSingle(values) : null);
        }

        await Check("/early", HttpStatusCode.NoContent, null);
        await Check("/blocked", HttpStatusCode.Forbidden, "PASSED");
        await Check("/blocked", HttpStatusCode.TooManyRequests, "REJECTED");
        await Check("/dry", HttpStatusCode.Forbidden, null);
        await Check("/dry?key=x", HttpStatusCode.Forbidden, "PASSED");
        await Check("/dry?key=x", HttpStatusCode.Forbidden, "DELAYED_DRY_RUN");
        await Check("/dry?key=x", HttpStatusCode.Forbidden, "REJECTED_DRY_RUN");
    }
}
