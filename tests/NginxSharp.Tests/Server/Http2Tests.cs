using System.Net;
using NginxSharp.Configuration;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class Http2Tests(TestContext testContext)
{
    [TestMethod]
    public async Task ServesH2cPriorKnowledgeOnPlainListen()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                server {
                    listen 127.0.0.1:{{port}};
                    http2 on;
                    location / { return 200 $http2; }
                }
            }
            """);

        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{port}/", testContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("h2c", await response.Content.ReadAsStringAsync(testContext.CancellationToken));
        Assert.AreEqual(HttpVersion.Version20, response.Version);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task XrayForwardingAcceptsBothVersionsAfterProxyHeader(bool binary)
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { http2 on;
                server { listen 127.0.0.1:{{port}} proxy_protocol;
                    set_real_ip_from 127.0.0.1; real_ip_header proxy_protocol;
                    location / { return 200 "$remote_addr|$http2"; }
                }
            }
            """);
        byte[] prefix = binary
            ? [.. "\r\n\r\n\0\r\nQUIT\n"u8, 0x21, 0x11, 0, 12, 192, 0, 2, 1, 127, 0, 0, 1, 1, 2, 1, 187]
            : "PROXY TCP4 192.0.2.1 127.0.0.1 258 443\r\n"u8.ToArray();
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (_, token) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, port, token);
                var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                await stream.WriteAsync(prefix, token);
                return stream;
            },
        })
        { Timeout = TimeSpan.FromSeconds(10) };
        foreach (Version? version in new[] { HttpVersion.Version20, HttpVersion.Version11 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{port}/")
            {
                Version = version,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, testContext.CancellationToken);
            Assert.AreEqual(version, response.Version);
            Assert.AreEqual(version.Major == 2 ? "192.0.2.1|h2c" : "192.0.2.1|", await response.Content.ReadAsStringAsync(testContext.CancellationToken));
        }
    }

    [TestMethod]
    public async Task ForwardedHttpsSchemeSurvivesFragmentedPreface()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server { listen 127.0.0.1:{{port}} proxy_protocol; http2 on;
                location / { return 200 "forwarded-$http2"; }
            } }
            """);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        CancellationToken token = timeout.Token;
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        using System.Net.Sockets.NetworkStream stream = client.GetStream();
        await stream.WriteAsync("PROXY TCP4 192.0.2.1 127.0.0.1 258 443\r\nPRI *"u8.ToArray(), token);
        await Task.Delay(30, token);
        // SETTINGS, then HPACK GET / with :scheme=https as sent before TLS termination.
        byte[] frames = [.. " HTTP/2.0\r\n\r\nSM\r\n\r\n"u8, 0,0,0,4,0,0,0,0,0,
            0,0,14,1,5,0,0,0,1, 0x82,0x84,0x87,0x01,9,.. "localhost"u8];
        await stream.WriteAsync(frames, token);
        byte[] header = new byte[9];
        while (true)
        {
            await stream.ReadExactlyAsync(header, token);
            byte[] payload = new byte[(header[0] << 16) | (header[1] << 8) | header[2]];
            await stream.ReadExactlyAsync(payload, token);
            if (header[3] == 0)
            {
                Assert.AreEqual("forwarded-h2c", System.Text.Encoding.ASCII.GetString(payload));
                break;
            }
        }
    }

    [TestMethod]
    public async Task QuicAndTlsSharePortNumber()
    {
        if (!((OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && System.Net.Quic.QuicListener.IsSupported))
        {
            Assert.Inconclusive("QUIC is unavailable");
        }
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server {
                listen 127.0.0.1:{{port}} ssl;
                listen 127.0.0.1:{{port}} quic;
                http2 on;
                ssl_certificate local.crt; ssl_certificate_key local.key;
                location / { return 200 $server_protocol; }
            } }
            """, dir => TlsTests.WriteSelfSigned(dir, "local", "localhost"));
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new() { RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.Subject == "CN=localhost" },
        })
        { Timeout = TimeSpan.FromSeconds(10) };
        foreach (Version? version in new[] { HttpVersion.Version30, HttpVersion.Version20 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{port}/")
            {
                Version = version,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, testContext.CancellationToken);
            Assert.AreEqual(version, response.Version);
            Assert.AreEqual($"HTTP/{version.Major}", await response.Content.ReadAsStringAsync(testContext.CancellationToken));
        }
    }

    [TestMethod]
    public void RejectsHttp3WithoutTlsAtCompileTime()
    {
        using var dir = new TempDir();
        ConfigException ex = Assert.ThrowsExactly<NginxSharp.Configuration.ConfigException>(() => TestConfig.Compile("events {} http { server { listen 127.0.0.1:8443 quic; } }", dir));
        Assert.Contains("ssl_certificate", ex.Message, StringComparison.Ordinal);
    }
}
