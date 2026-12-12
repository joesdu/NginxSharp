using Microsoft.AspNetCore.Http;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Modules.Access;
using NginxSharp.Server.Modules.StaticFiles;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Util;

namespace NginxSharp.Tests.Server;

public class UnitTests
{
    [Theory]
    [InlineData("/a/b", "/a/b")]
    [InlineData("/a//b/", "/a/b/")]
    [InlineData("/a/./b/../c", "/a/c")]
    [InlineData("/a/b/..", "/a/")]
    [InlineData("/%41%20b", "/A b")]
    [InlineData("/", "/")]
    [InlineData("/..", null)]
    [InlineData("/a/%2e%2e/%2e%2e/etc", null)]
    [InlineData("/a%00b", null)]
    public void NormalizesUris(string raw, string? expected) =>
        Assert.Equal(expected, UriNormalizer.Normalize(raw, mergeSlashes: true));

    [Fact]
    public void ReusesNormalizedPathsWithoutSkippingDecoding()
    {
        const string asset = "/assets/site.css";
        Assert.Same(asset, UriNormalizer.Normalize(asset, mergeSlashes: true));
        Assert.Equal("/a//b", UriNormalizer.Normalize("/a/%2Fb", mergeSlashes: false));
        Assert.Equal("/a/b", UriNormalizer.Normalize("/a/%2Fb", mergeSlashes: true));
        Assert.Equal("/a/b", UriNormalizer.Normalize("/a/%2E/b", mergeSlashes: false));
    }

    [Theory]
    [InlineData("10", 10L)]
    [InlineData("10k", 10L * 1024)]
    [InlineData("1m", 1024L * 1024)]
    [InlineData("2G", 2L * 1024 * 1024 * 1024)]
    public void ParsesSizes(string value, long expected)
    {
        Assert.True(NginxValues.TryParseSize(value, out var size));
        Assert.Equal(expected, size);
    }

    [Theory]
    [InlineData("30", 30.0)]
    [InlineData("500ms", 0.5)]
    [InlineData("1h 30m", 5400.0)]
    [InlineData("1d", 86400.0)]
    public void ParsesTimes(string value, double seconds)
    {
        Assert.True(NginxValues.TryParseTime(value, out var time));
        Assert.Equal(seconds, time.TotalSeconds, 3);
    }

    [Fact]
    public void Md5CryptMatchesReferenceVector() =>
        Assert.Equal("$1$3azHgidD$SrJPt7B.9rekpmwJwtON31", Htpasswd.Md5Crypt("password", "3azHgidD", "$1$"));

    [Fact]
    public void VerifiesHtpasswdSchemes()
    {
        Assert.True(Htpasswd.Check("{PLAIN}secret", "secret"));
        Assert.False(Htpasswd.Check("{PLAIN}secret", "nope"));
        Assert.True(Htpasswd.Check("{SHA}5en6G6MezRroT3XKqkdPOmY/BfQ=", "secret"));
        var apr = Htpasswd.Md5Crypt("secret", "abcdefgh");
        Assert.True(Htpasswd.Check(apr, "secret"));
        Assert.False(Htpasswd.Check(apr, "Secret"));
        Assert.Null(Htpasswd.Check("$2y$10$abcdefghijklmnopqrstuv", "x"));
    }

    [Theory]
    [InlineData("bytes=0-99", 1000L, 0L, 99L)]
    [InlineData("bytes=900-", 1000L, 900L, 999L)]
    [InlineData("bytes=-100", 1000L, 900L, 999L)]
    [InlineData("bytes=0-5000", 1000L, 0L, 999L)]
    public void ParsesRanges(string header, long length, long start, long end) =>
        Assert.Equal((start, end), StaticFileHandler.ParseRange(header, length));

    [Fact]
    public void UnsatisfiableRangeReturnsNull() => Assert.Null(StaticFileHandler.ParseRange("bytes=2000-", 1000));

    [Theory]
    [InlineData("gzip, deflate, br", true)]
    [InlineData("br;q=1.0, gzip;q=0.5", true)]
    [InlineData("gzip;q=0", false)]
    [InlineData("deflate", false)]
    [InlineData("", false)]
    public void DetectsGzipSupport(string header, bool expected) => Assert.Equal(expected, GzipFilter.AcceptsGzip(header));

    [Fact]
    public void SmoothWeightedRoundRobinMatchesNginx()
    {
        var a = new UpstreamPeer("a", 80, 5, 1, TimeSpan.FromSeconds(10), false, false);
        var b = new UpstreamPeer("b", 80, 1, 1, TimeSpan.FromSeconds(10), false, false);
        var c = new UpstreamPeer("c", 80, 1, 1, TimeSpan.FromSeconds(10), false, false);
        var group = new UpstreamGroup("g", [a, b, c], BalancerKind.RoundRobin);
        var ctx = FakeContext();

        var sequence = string.Concat(Enumerable.Range(0, 7).Select(_ =>
        {
            var p = group.Select(ctx, new HashSet<UpstreamPeer>())!;
            p.Release(false);
            return p.Host;
        }));

        Assert.Equal("aabacaa", sequence);
    }

    [Fact]
    public void FailedPeersAreSkippedUntilFailTimeout()
    {
        var a = new UpstreamPeer("a", 80, 1, 1, TimeSpan.FromMinutes(5), false, false);
        var b = new UpstreamPeer("b", 80, 1, 1, TimeSpan.FromMinutes(5), false, false);
        var backup = new UpstreamPeer("z", 80, 1, 1, TimeSpan.FromMinutes(5), true, false);
        var group = new UpstreamGroup("g", [a, b, backup], BalancerKind.RoundRobin);
        var ctx = FakeContext();

        group.Select(ctx, new HashSet<UpstreamPeer>([b]))!.Release(true);
        for (var i = 0; i < 4; i++)
        {
            var p = group.Select(ctx, new HashSet<UpstreamPeer>())!;
            Assert.Equal("b", p.Host);
            p.Release(false);
        }

        group.Select(ctx, new HashSet<UpstreamPeer>([a]))!.Release(true);
        var fallback = group.Select(ctx, new HashSet<UpstreamPeer>())!;
        Assert.Equal("z", fallback.Host);
    }

    [Fact]
    public void ConsistentHashIsStable()
    {
        var peers = Enumerable.Range(0, 4).Select(i => new UpstreamPeer($"h{i}", 80, 1, 1, TimeSpan.FromSeconds(10), false, false)).ToList();
        using var dir = new TempDir();
        var registry = new NginxSharp.Server.Variables.VariableRegistry();
        var group = new UpstreamGroup("g", peers, BalancerKind.Hash, NginxSharp.Server.Variables.ComplexValue.Parse("$request_uri", registry), consistent: true);
        var first = group.Select(FakeContext("/item/42"), new HashSet<UpstreamPeer>())!;
        first.Release(false);
        for (var i = 0; i < 5; i++)
        {
            var again = group.Select(FakeContext("/item/42"), new HashSet<UpstreamPeer>())!;
            Assert.Same(first, again);
            again.Release(false);
        }
    }

    private static RequestContext FakeContext(string path = "/")
    {
        using var dir = new TempDir();
        var config = TestConfig.Compile("events {} http { access_log off; server { listen 8080; } }", dir);
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.1.2.3");
        return new RequestContext(http, config);
    }
}
