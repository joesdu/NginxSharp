using System.Text.Json;
using Microsoft.AspNetCore.Http;
using NginxSharp.Server.Model;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Modules.Access;
using NginxSharp.Server.Modules.StaticFiles;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class UnitTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("/a/b", "/a/b")]
    [DataRow("/a//b/", "/a/b/")]
    [DataRow("/a/./b/../c", "/a/c")]
    [DataRow("/a/b/..", "/a/")]
    [DataRow("/%41%20b", "/A b")]
    [DataRow("/", "/")]
    [DataRow("/..", null)]
    [DataRow("/a/%2e%2e/%2e%2e/etc", null)]
    [DataRow("/a%00b", null)]
    public void NormalizesUris(string raw, string? expected) => Assert.AreEqual(expected, UriNormalizer.Normalize(raw, mergeSlashes: true));

    [TestMethod]
    public void ReusesNormalizedPathsWithoutSkippingDecoding()
    {
        const string asset = "/assets/site.css";
        Assert.AreSame(asset, UriNormalizer.Normalize(asset, mergeSlashes: true));
        Assert.AreEqual("/a//b", UriNormalizer.Normalize("/a/%2Fb", mergeSlashes: false));
        Assert.AreEqual("/a/b", UriNormalizer.Normalize("/a/%2Fb", mergeSlashes: true));
        Assert.AreEqual("/a/b", UriNormalizer.Normalize("/a/%2E/b", mergeSlashes: false));
    }

    [TestMethod]
    public void ComplexValueHotPathReportsSingleResultAllocation()
    {
        using var dir = new TempDir();
        RuntimeConfig config = TestConfig.Compile("events {} http { access_log off; server { listen 8080; } }", dir);
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = "/asset";
        var ctx = new RequestContext(http, config);
        var registry = new NginxSharp.Server.Variables.VariableRegistry();
        ComplexValue value = ComplexValue.Parse("/prefix$uri:$request_method", registry);

        Assert.AreEqual("/prefix/asset:GET", value.Evaluate(ctx));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        const int iterations = 256;
        long before = GC.GetAllocatedBytesForCurrentThread();
        string result = "";
        for (int i = 0; i < iterations; i++)
        {
            result = value.Evaluate(ctx);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual("/prefix/asset:GET", result);
        TestContext.WriteLine($"ComplexValue multi-part allocation: {allocated / (double)iterations:F1} bytes/evaluation");
        string? baselinePath = Environment.GetEnvironmentVariable("NGINXSHARP_BASELINE_OUTPUT");
        if (baselinePath is not null)
        {
            File.WriteAllText(baselinePath, JsonSerializer.Serialize(new
            {
                iterations,
                allocatedBytes = allocated,
                bytesPerEvaluation = allocated / (double)iterations,
            }));
        }

        Assert.IsTrue(allocated < iterations * 128, $"Expected one short result allocation per evaluation, observed {allocated} bytes.");
    }

    [TestMethod]
    [DataRow("10", 10L)]
    [DataRow("10k", 10L * 1024)]
    [DataRow("1m", 1024L * 1024)]
    [DataRow("2G", 2L * 1024 * 1024 * 1024)]
    public void ParsesSizes(string value, long expected)
    {
        Assert.IsTrue(NginxValues.TryParseSize(value, out long size));
        Assert.AreEqual(expected, size);
    }

    [TestMethod]
    [DataRow("30", 30.0)]
    [DataRow("500ms", 0.5)]
    [DataRow("1h 30m", 5400.0)]
    [DataRow("1d", 86400.0)]
    public void ParsesTimes(string value, double seconds)
    {
        Assert.IsTrue(NginxValues.TryParseTime(value, out TimeSpan time));
        Assert.AreEqual(seconds, Math.Round(time.TotalSeconds, 3));
    }

    [TestMethod]
    public void Md5CryptMatchesReferenceVector() => Assert.AreEqual("$1$3azHgidD$SrJPt7B.9rekpmwJwtON31", Htpasswd.Md5Crypt("password", "3azHgidD", "$1$"));

    [TestMethod]
    public void VerifiesHtpasswdSchemes()
    {
        Assert.IsTrue(Htpasswd.Check("{PLAIN}secret", "secret"));
        Assert.IsFalse(Htpasswd.Check("{PLAIN}secret", "nope"));
        Assert.IsTrue(Htpasswd.Check("{SHA}5en6G6MezRroT3XKqkdPOmY/BfQ=", "secret"));
        string apr = Htpasswd.Md5Crypt("secret", "abcdefgh");
        Assert.IsTrue(Htpasswd.Check(apr, "secret"));
        Assert.IsFalse(Htpasswd.Check(apr, "Secret"));
        Assert.IsNull(Htpasswd.Check("$2y$10$abcdefghijklmnopqrstuv", "x"));
    }

    [TestMethod]
    [DataRow("bytes=0-99", 1000L, 0L, 99L)]
    [DataRow("bytes=900-", 1000L, 900L, 999L)]
    [DataRow("bytes=-100", 1000L, 900L, 999L)]
    [DataRow("bytes=0-5000", 1000L, 0L, 999L)]
    public void ParsesRanges(string header, long length, long start, long end) => Assert.AreEqual((start, end), StaticFileHandler.ParseRange(header, length));

    [TestMethod]
    public void UnsatisfiableRangeReturnsNull() => Assert.IsNull(StaticFileHandler.ParseRange("bytes=2000-", 1000));

    [TestMethod]
    [DataRow("gzip, deflate, br", true)]
    [DataRow("br;q=1.0, gzip;q=0.5", true)]
    [DataRow("gzip;q=0", false)]
    [DataRow("deflate", false)]
    [DataRow("", false)]
    public void DetectsGzipSupport(string header, bool expected) => Assert.AreEqual(expected, GzipFilter.AcceptsGzip(header));

    [TestMethod]
    public void SmoothWeightedRoundRobinMatchesNginx()
    {
        var a = new UpstreamPeer("a", 80, 5, 1, TimeSpan.FromSeconds(10), false, false);
        var b = new UpstreamPeer("b", 80, 1, 1, TimeSpan.FromSeconds(10), false, false);
        var c = new UpstreamPeer("c", 80, 1, 1, TimeSpan.FromSeconds(10), false, false);
        var group = new UpstreamGroup("g", [a, b, c], BalancerKind.RoundRobin);
        RequestContext ctx = FakeContext();

        string sequence = string.Concat(Enumerable.Range(0, 7).Select(_ =>
        {
            UpstreamPeer p = group.Select(ctx, new HashSet<UpstreamPeer>())!;
            p.Release(false);
            return p.Host;
        }));

        Assert.AreEqual("aabacaa", sequence);
    }

    [TestMethod]
    public void FailedPeersAreSkippedUntilFailTimeout()
    {
        var a = new UpstreamPeer("a", 80, 1, 1, TimeSpan.FromMinutes(5), false, false);
        var b = new UpstreamPeer("b", 80, 1, 1, TimeSpan.FromMinutes(5), false, false);
        var backup = new UpstreamPeer("z", 80, 1, 1, TimeSpan.FromMinutes(5), true, false);
        var group = new UpstreamGroup("g", [a, b, backup], BalancerKind.RoundRobin);
        RequestContext ctx = FakeContext();

        group.Select(ctx, new HashSet<UpstreamPeer>([b]))!.Release(true);
        for (int i = 0; i < 4; i++)
        {
            UpstreamPeer p = group.Select(ctx, new HashSet<UpstreamPeer>())!;
            Assert.AreEqual("b", p.Host);
            p.Release(false);
        }

        group.Select(ctx, new HashSet<UpstreamPeer>([a]))!.Release(true);
        UpstreamPeer fallback = group.Select(ctx, new HashSet<UpstreamPeer>())!;
        Assert.AreEqual("z", fallback.Host);
    }

    [TestMethod]
    public void ConsistentHashIsStable()
    {
        var peers = Enumerable.Range(0, 4).Select(i => new UpstreamPeer($"h{i}", 80, 1, 1, TimeSpan.FromSeconds(10), false, false)).ToList();
        using var dir = new TempDir();
        var registry = new NginxSharp.Server.Variables.VariableRegistry();
        var group = new UpstreamGroup("g", peers, BalancerKind.Hash, NginxSharp.Server.Variables.ComplexValue.Parse("$request_uri", registry), consistent: true);
        UpstreamPeer first = group.Select(FakeContext("/item/42"), new HashSet<UpstreamPeer>())!;
        first.Release(false);
        for (int i = 0; i < 5; i++)
        {
            UpstreamPeer again = group.Select(FakeContext("/item/42"), new HashSet<UpstreamPeer>())!;
            Assert.AreSame(first, again);
            again.Release(false);
        }
    }

    private static RequestContext FakeContext(string path = "/")
    {
        using var dir = new TempDir();
        RuntimeConfig config = TestConfig.Compile("events {} http { access_log off; server { listen 8080; } }", dir);
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.1.2.3");
        return new RequestContext(http, config);
    }
}
