using System.Net;
using NginxSharp.Configuration;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Variables;

namespace NginxSharp.Tests.Server;

public class RateLimitTests
{
    private static RateZone Zone(string name, int rate = 1, long size = 32768) =>
        new(name, ComplexValue.Parse("$binary_remote_addr", new VariableRegistry()), size, rate, 1000);

    private static RateLimitSettings Limits(params RateRule[] rules) => new(rules, 503, false, DiagnosticLevel.Error);

    [Fact]
    public void BurstDrainsAndRejectedRequestsDoNotConsumeOtherZones()
    {
        var slow = Zone("slow");
        var fast = Zone("fast", 2);
        var limits = Limits(new RateRule(fast, 3, 0), new RateRule(slow, 2, 1));
        Assert.Equal(0, limits.Reserve(["a", "b"], 0).Wait);
        Assert.Equal(500, limits.Reserve(["a", "b"], 0).Wait);
        Assert.Equal(900, limits.Reserve(["a", "b"], 100).Wait);
        Assert.Equal(-1, limits.Reserve(["new", "b"], 200).Wait);
        Assert.Equal(0, limits.Reserve(["new", ""], 200).Wait);
        Assert.Equal(0, limits.Reserve(["a", "b"], 3000).Wait);
    }

    [Fact]
    public void ConcurrentBurstIsBoundedAndLeastRecentlyUsedKeysAreEvicted()
    {
        var limits = Limits(new RateRule(Zone("small", size: 260), 2, int.MaxValue));
        var passed = 0;
        Parallel.For(0, 100, _ =>
        {
            if (limits.Reserve(["a"], 0).Wait == 0)
            {
                Interlocked.Increment(ref passed);
            }
        });
        Assert.Equal(3, passed);
        Assert.Equal(0, limits.Reserve(["b"], 0).Wait);
        Assert.Equal(0, limits.Reserve(["c"], 0).Wait);
        Assert.Equal(0, limits.Reserve(["a"], 0).Wait);
    }

    [Theory]
    [InlineData("limit_req zone=unknown;")]
    [InlineData("limit_req zone=z; limit_req zone=z;")]
    [InlineData("limit_req zone=z burst=0;")]
    [InlineData("limit_req zone=z delay=1 nodelay;")]
    [InlineData("limit_req_status 399;")]
    [InlineData("limit_req_log_level crit;")]
    [InlineData("limit_req_zone $uri zone=other:32k rate=0r/m;")]
    [InlineData("limit_req_zone $uri zone=z:32k rate=2r/s;")]
    public void InvalidLimitsFailCompilation(string directive)
    {
        using var dir = new TempDir();
        Assert.Throws<ConfigException>(() => TestConfig.Compile($$"""events {} http { limit_req_zone $uri zone=z:32k rate=1r/s; {{directive}} server {} }""", dir));
    }

    [Fact]
    public async Task PreaccessInheritsRulesAndReportsDryRunWithoutBlocking()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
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
        using var client = RunningServer.Client(port);
        async Task Check(string uri, HttpStatusCode code, string? expected)
        {
            using var response = await client.GetAsync(uri, TestContext.Current.CancellationToken);
            Assert.Equal(code, response.StatusCode);
            Assert.Equal(expected, response.Headers.TryGetValues("X-Limit", out var values) ? Assert.Single(values) : null);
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
