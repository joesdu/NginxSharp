using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class ProxyProtocolTests(TestContext testContext)
{
    private const string Request = "GET / HTTP/1.1\r\nHost: a.test\r\nConnection: close\r\n\r\n";
    private const string Signature = "0D0A0D0A000D0A515549540A";

    [TestMethod]
    public async Task BinaryHeaderPrecedesTlsAndDoesNotChangePeer()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server {
                listen 127.0.0.1:{{port}} ssl proxy_protocol;
                ssl_certificate a.crt;
                ssl_certificate_key a.key;
                return 200 "$scheme|$remote_addr|$proxy_protocol_addr|$proxy_protocol_port";
            } }
            """, dir => TlsTests.WriteSelfSigned(dir, "a", "a.test"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken token = deadline.Token;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        NetworkStream stream = client.GetStream();
        byte[] frame = Convert.FromHexString(Signature + "21210028" + "20010DB8000000000000000000000001" +
            "00000000000000000000000000000001" + "303901BB" + "04000100");
        await stream.WriteAsync(frame.AsMemory(0, 7), token);
        await stream.WriteAsync(frame.AsMemory(7), token);
        using var tls = new SslStream(stream, false, (_, cert, _, _) => cert?.Subject == "CN=a.test");
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "a.test" }, token);
        await tls.WriteAsync(Encoding.ASCII.GetBytes(Request), token);
        using var reader = new StreamReader(tls);
        Assert.Contains("https|127.0.0.1|2001:db8::1|12345", await reader.ReadToEndAsync(token), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task WildcardReloadUsesExactGroupAndMergesVirtualHosts()
    {
        int port = TestConfig.FreePort();
        string Config(string wildcard, string exact) => $$"""
            events {} http {
                server { listen {{port}} {{wildcard}}; return 200 wildcard; }
                server { listen 127.0.0.1:{{port}}; server_name a.test; return 200 "exact|$proxy_protocol_addr|$proxy_protocol_port"; }
                server { listen 127.0.0.1:{{port}} {{exact}}; server_name b.test; return 200 b; }
            }
            """;
        await using RunningServer server = await RunningServer.StartAsync(Config("proxy_protocol", ""));
        Assert.Contains("exact||", await SendAsync(port, []), StringComparison.Ordinal);
        _ = server.Dir.Write("conf/nginx.conf", Config("", "proxy_protocol"));
        Assert.IsNull(await server.Host.ReloadAsync());
        Assert.AreEqual(string.Empty, await SendAsync(port, []));
        Assert.Contains("exact|192.0.2.8|12345", await SendAsync(port, Convert.FromHexString(Signature + "2111000CC00002087F00000130390050")), StringComparison.Ordinal);
        Assert.Contains("exact|2001:db8::1|123", await SendAsync(port, "PROXY TCP6 2001:db8::1 ::1 123 80\r\n"u8.ToArray()), StringComparison.Ordinal);
        Assert.Contains("exact||", await SendAsync(port, "PROXY UNKNOWN\r\n"u8.ToArray()), StringComparison.Ordinal);
        Assert.Contains("exact||", await SendAsync(port, Convert.FromHexString(Signature + "20000002ABCD")), StringComparison.Ordinal);
        _ = server.Dir.Write("conf/nginx.conf", Config("", ""));
        Assert.IsNull(await server.Host.ReloadAsync());
        Assert.IsFalse(Assert.ContainsSingle(server.Host.Bindings).ProxyProtocol);
        Assert.Contains("exact||", await SendAsync(port, []), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task MalformedOrOversizedHeadersNeverReachHttp()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server { listen 127.0.0.1:{{port}} proxy_protocol; return 200 ok; } }
            """);
        Assert.AreEqual(string.Empty, await SendAsync(port, "PROXY TCP4 127.1 127.0.0.1 1 2\r\n"u8.ToArray()));
        Assert.AreEqual(string.Empty, await SendAsync(port, "PROXY TCP4 127.0.0.1 ::1 1 2\r\n"u8.ToArray()));
        Assert.AreEqual(string.Empty, await SendAsync(port, "PROXY TCP4 127.0.0.1 127.0.0.1 1 65536\r\n"u8.ToArray()));
        Assert.AreEqual(string.Empty, await SendAsync(port, Encoding.ASCII.GetBytes("PROXY UNKNOWN " + new string('x', 110) + "\r\n")));
        Assert.AreEqual(string.Empty, await SendAsync(port, Convert.FromHexString(Signature + "21110000")));
        Assert.AreEqual(string.Empty, await SendAsync(port, Convert.FromHexString(Signature + "2111FFFF")));
    }

    private async Task<string> SendAsync(int port, byte[] prefix)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        NetworkStream stream = client.GetStream();
        byte[] bytes = [.. prefix, .. Encoding.ASCII.GetBytes(Request)];
        await stream.WriteAsync(bytes, deadline.Token);
        using var reader = new StreamReader(stream);
        try
        {
            return await reader.ReadToEndAsync(deadline.Token);
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            return string.Empty;
        }
    }
}
