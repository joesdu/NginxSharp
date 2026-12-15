using System.Net;
using System.Runtime.Versioning;
using NginxSharp.Server.Util;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class Http3PolicyTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    private static bool QuicAvailable =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && System.Net.Quic.QuicListener.IsSupported;

    [TestMethod]
    public async Task Http3OffAnswersMisdirectedAndQuicRetryFollowsReload()
    {
        if (!QuicAvailable)
        {
            Assert.Inconclusive("QUIC is unavailable");
        }

        int port = TestConfig.FreePort();
        string config = $$"""
            events {}
            http {
                ssl_certificate local.crt;
                ssl_certificate_key local.key;
                http2 on;
                server {
                    listen 127.0.0.1:{{port}} ssl;
                    listen 127.0.0.1:{{port}} quic;
                    server_name localhost;
                    quic_retry on;
                    location / { return 200 "on $server_protocol"; }
                }
                server {
                    listen 127.0.0.1:{{port}} ssl;
                    listen 127.0.0.1:{{port}} quic;
                    server_name off.test;
                    http3 off;
                    location / { return 200 "off $server_protocol"; }
                }
            }
            """;
        await using RunningServer server = await RunningServer.StartAsync(config, dir => TlsTests.WriteSelfSigned(dir, "local", "localhost"));
        Assert.AreEqual(0, RetryPercent());

        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new() { RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.Subject == "CN=localhost" },
        })
        { Timeout = TimeSpan.FromSeconds(10) };

        // Every connection is validated with a Retry first; the client completes it transparently.
        (HttpStatusCode status, string body) = await GetAsync(client, port, "localhost", HttpVersion.Version30);
        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.AreEqual("on HTTP/3", body);

        (status, _) = await GetAsync(client, port, "off.test", HttpVersion.Version30);
        Assert.AreEqual(HttpStatusCode.MisdirectedRequest, status);
        (status, body) = await GetAsync(client, port, "off.test", HttpVersion.Version20);
        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.AreEqual("off HTTP/2", body);

        _ = server.Dir.Write("conf/nginx.conf", config.Replace("quic_retry on;", "", StringComparison.Ordinal));
        Assert.IsNull(await server.Host.ReloadAsync());
        Assert.AreEqual(65, RetryPercent());
    }

    [TestMethod]
    public void WarnsWhenEveryServerOfAQuicListenerDisablesHttp3()
    {
        using var dir = new TempDir();
        TlsTests.WriteSelfSigned(dir, "local", "localhost");
        NginxSharp.Server.Model.RuntimeConfig config = TestConfig.Compile("""
            events {}
            http {
                server {
                    listen 127.0.0.1:8443 quic;
                    ssl_certificate local.crt; ssl_certificate_key local.key;
                    http3 off;
                }
            }
            """, dir);
        Assert.IsTrue(config.Diagnostics.Any(d => d.Message.Contains("the QUIC listener is not opened", StringComparison.Ordinal)));
        Assert.IsEmpty(NginxSharp.Server.Hosting.NginxHost.ComputeBindings(config).Where(b => b.Http3));
    }

    private static int RetryPercent() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? ReadRetryPercent() : -1;

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static int ReadRetryPercent() => MsQuicSettings.RetryMemoryPercent;

    private async Task<(HttpStatusCode, string)> GetAsync(HttpClient client, int port, string host, Version version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{port}/")
        {
            Version = version,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Host = host;
        using HttpResponseMessage response = await client.SendAsync(request, Token);
        Assert.AreEqual(version, response.Version);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Token));
    }
}
