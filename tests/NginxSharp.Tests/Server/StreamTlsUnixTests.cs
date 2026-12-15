using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NginxSharp.Configuration;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class StreamTlsUnixTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task TerminatesTlsAndOriginatesVerifiedUpstreamTls()
    {
        int echo = TestConfig.FreePort();
        int secure = TestConfig.FreePort();
        int bridge = TestConfig.FreePort();
        int mismatch = TestConfig.FreePort();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task backend = EchoAsync(new IPEndPoint(IPAddress.Loopback, echo), stop.Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            stream {
                ssl_certificate front.crt;
                ssl_certificate_key front.key;
                ssl_session_cache shared:stream:1m;
                server {
                    listen 127.0.0.1:{{secure}} ssl;
                    ssl_handshake_timeout 5s;
                    proxy_pass 127.0.0.1:{{echo}};
                }
                server {
                    listen 127.0.0.1:{{bridge}};
                    proxy_pass 127.0.0.1:{{secure}};
                    proxy_ssl on;
                    proxy_ssl_verify on;
                    proxy_ssl_trusted_certificate front.crt;
                    proxy_ssl_name front.test;
                    proxy_ssl_server_name on;
                }
                server {
                    listen 127.0.0.1:{{mismatch}};
                    proxy_pass 127.0.0.1:{{secure}};
                    proxy_ssl on;
                    proxy_ssl_verify on;
                    proxy_ssl_trusted_certificate front.crt;
                    proxy_ssl_name other.test;
                }
            }
            """, dir => TlsTests.WriteSelfSigned(dir, "front", "front.test"));

        using X509Certificate2 trusted = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(server.Prefix, "conf", "front.crt")));
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, secure, Token);
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "front.test",
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate?.GetCertHashString() == trusted.GetCertHashString(),
            }, Token);
            Assert.AreEqual("direct tls", await RoundTripAsync(tls, "direct tls"));
        }

        Assert.AreEqual("bridged", await RoundTripTcpAsync(bridge, "bridged"));

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, mismatch, Token);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync("x"u8.ToArray(), Token);
            try
            {
                Assert.AreEqual(0, await stream.ReadAsync(new byte[1], Token));
            }
            catch (IOException)
            {
                // A reset is as good as a close: nothing reached the echo server.
            }
        }

        await stop.CancelAsync();
        await backend;
    }

    [TestMethod]
    public async Task StreamAndHttpUseUnixDomainSockets()
    {
        string streamSocket = SocketPath();
        string httpSocket = SocketPath();
        int echo = TestConfig.FreePort();
        int front = TestConfig.FreePort();
        int http = TestConfig.FreePort();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task backend = EchoAsync(new IPEndPoint(IPAddress.Loopback, echo), stop.Token);
        try
        {
            await using RunningServer server = await RunningServer.StartAsync($$"""
                events {}
                stream {
                    upstream local { server unix:{{streamSocket}}; }
                    server { listen unix:{{streamSocket}}; proxy_pass 127.0.0.1:{{echo}}; }
                    server { listen 127.0.0.1:{{front}}; proxy_pass local; }
                }
                http {
                    access_log off;
                    server { listen unix:{{httpSocket}}; location / { return 200 "$request_uri $host"; } }
                    server {
                        listen 127.0.0.1:{{http}};
                        add_header X-Upstream $upstream_addr;
                        location /app/ { proxy_pass http://unix:{{httpSocket}}:/inner/; }
                    }
                }
                """);

            using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(streamSocket), Token);
                await using var stream = new NetworkStream(socket);
                Assert.AreEqual("over unix", await RoundTripAsync(stream, "over unix"));
            }

            Assert.AreEqual("via group", await RoundTripTcpAsync(front, "via group"));

            using HttpClient client = RunningServer.Client(http);
            using HttpResponseMessage response = await client.GetAsync("/app/page?q=1", Token);
            Assert.AreEqual("/inner/page?q=1 localhost", await response.Content.ReadAsStringAsync(Token));
            Assert.AreEqual("unix:" + httpSocket, response.Headers.GetValues("X-Upstream").Single());
        }
        finally
        {
            await stop.CancelAsync();
            await backend;
        }
    }

    [TestMethod]
    [DataRow("server { listen 127.0.0.1:9000 udp ssl; proxy_pass 127.0.0.1:9001; }", "\"ssl\" parameter is incompatible with \"udp\"")]
    [DataRow("server { listen unix:/tmp/x udp; proxy_pass 127.0.0.1:9001; }", "invalid value \"udp\"")]
    [DataRow("server { listen 127.0.0.1:9000 ssl; proxy_pass 127.0.0.1:9001; }", "no \"ssl_certificate\" is defined")]
    [DataRow("server { listen 127.0.0.1:9000; proxy_pass 127.0.0.1:9001; proxy_ssl on; proxy_ssl_verify on; }", "no \"proxy_ssl_trusted_certificate\" for \"proxy_ssl_verify\"")]
    [DataRow("server { listen 127.0.0.1:9000; proxy_pass unix:; }", "invalid value \"unix:\"")]
    public void RejectsInvalidStreamTlsAndUnixSettings(string server, string message)
    {
        using var dir = new TempDir();
        ConfigException error = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($"events {{}} stream {{ {server} }}", dir));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    private static string SocketPath() => Path.Combine(Path.GetTempPath(), $"nxs-{Guid.NewGuid():N}"[..16] + ".sock").Replace('\\', '/');

    private async Task<string> RoundTripTcpAsync(int port, string text)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, Token);
        return await RoundTripAsync(client.GetStream(), text);
    }

    private async Task<string> RoundTripAsync(Stream stream, string text)
    {
        byte[] request = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(request, Token);
        await stream.FlushAsync(Token);
        byte[] response = new byte[request.Length];
        await stream.ReadExactlyAsync(response, Token);
        return Encoding.ASCII.GetString(response);
    }

    /// <summary>Echoes every connection until cancelled.</summary>
    private static async Task EchoAsync(IPEndPoint endpoint, CancellationToken token)
    {
        var listener = new TcpListener(endpoint);
        listener.Start();
        try
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(token);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        byte[] buffer = new byte[4096];
                        try
                        {
                            int count;
                            while ((count = await stream.ReadAsync(buffer, token)) > 0)
                            {
                                await stream.WriteAsync(buffer.AsMemory(0, count), token);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException)
                        {
                        }
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            listener.Stop();
        }
    }
}
