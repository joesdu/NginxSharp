using System.Net;
using System.Net.Sockets;
using System.Text;
using NginxSharp.Configuration;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class RealIpGeoTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task RealIpSelectsTrustedHopsBeforeRewriteAndAccess()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http {
                set_real_ip_from 127.0.0.0/8;
                set_real_ip_from 10.0.0.0/8;
                real_ip_header X-Forwarded-For;
                real_ip_recursive on;
                server {
                    listen 127.0.0.1:{{port}};
                    set $first $remote_addr;
                    location / { return 200 "$first|$remote_addr|$remote_port|$realip_remote_addr|$proxy_protocol_addr"; }
                    location /last { real_ip_recursive off; return 200 $remote_addr; }
                    location /untrusted { set_real_ip_from 192.0.2.1; return 200 $remote_addr; }
                    location /custom { real_ip_header X-Client; return 200 "$remote_addr|$remote_port"; }
                    location /private { deny 198.51.100.0/24; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1, 198.51.100.2:9876, 10.1.2.3");
        client.DefaultRequestHeaders.Add("X-Client", "[2001:db8::1]:8443");
        Assert.AreEqual("198.51.100.2|198.51.100.2|9876|127.0.0.1|", await client.GetStringAsync("/", Token));
        Assert.AreEqual("10.1.2.3", await client.GetStringAsync("/last", Token));
        Assert.AreEqual("127.0.0.1", await client.GetStringAsync("/untrusted", Token));
        Assert.AreEqual("2001:db8::1|8443", await client.GetStringAsync("/custom", Token));
        using HttpResponseMessage denied = await client.GetAsync("/private", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1, invalid");
        Assert.AreEqual("127.0.0.1", await client.GetStringAsync("/last", Token));
    }

    [TestMethod]
    public async Task GeoUsesLongestPrefixIncludesAndExplicitSource()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http {
                map $region $label { local yes; default no; }
                geo $region { default other; include networks.conf; 10.0.0.0/8 broad; }
                geo $arg_ip $zone { 2001:db8::/32 v6; 255.255.255.255 invalid; default unknown; }
                server {
                    listen 127.0.0.1:{{port}};
                    location / { set_real_ip_from 127.0.0.1; return 200 "$region|$label|$zone"; }
                }
            }
            """, dir => dir.Write("conf/networks.conf", "10.1.2.0/24 local; 10.1.2.3 exact;"));
        using HttpClient client = RunningServer.Client(port);
        Assert.AreEqual("other|no|unknown", await client.GetStringAsync("/?ip=192.0.2.1", Token));
        client.DefaultRequestHeaders.Add("X-Real-IP", "10.1.2.4");
        Assert.AreEqual("local|yes|v6", await client.GetStringAsync("/?ip=2001:db8::7", Token));
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-Real-IP", "10.1.2.3");
        Assert.AreEqual("exact|no|invalid", await client.GetStringAsync("/?ip=bad", Token));
    }

    [TestMethod]
    public async Task LimitKeysUseEffectiveAddressOnEachRequest()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http {
                limit_req_zone $binary_remote_addr zone=ip:32k rate=1r/m;
                server {
                    listen 127.0.0.1:{{port}};
                    location / { set_real_ip_from 127.0.0.1; limit_req zone=ip; root html; }
                }
            }
            """, dir => dir.Write("html/file.txt", "ok"));
        using HttpClient client = RunningServer.Client(port);
        client.DefaultRequestHeaders.Add("X-Real-IP", "192.0.2.1");
        Assert.AreEqual("ok", await client.GetStringAsync("/file.txt", Token));
        using HttpResponseMessage rejected = await client.GetAsync("/file.txt", Token);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-Real-IP", "192.0.2.2");
        Assert.AreEqual("ok", await client.GetStringAsync("/file.txt", Token));
    }

    [TestMethod]
    public async Task ProxyProtocolPreservesOriginalPeer()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server {
                listen 127.0.0.1:{{port}} proxy_protocol;
                set_real_ip_from 127.0.0.1;
                real_ip_header proxy_protocol;
                return 200 "$remote_addr|$remote_port|$proxy_protocol_addr|$proxy_protocol_port|$realip_remote_addr|$realip_remote_port";
            } }
            """);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, Token);
        IPEndPoint original = Assert.IsInstanceOfType<IPEndPoint>(client.Client.LocalEndPoint);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"PROXY TCP4 192.0.2.8 127.0.0.1 12345 {port}\r\nGET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"), Token);
        using var reader = new StreamReader(stream);
        Assert.Contains($"192.0.2.8|12345|192.0.2.8|12345|127.0.0.1|{original.Port}", await reader.ReadToEndAsync(Token), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("geo $country { 10.0.0.0/33 invalid; }")]
    [DataRow("set_real_ip_from 127.1;")]
    [DataRow("real_ip_recursive maybe;")]
    public void InvalidSettingsFailAtLoad(string directive)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($"events {{}} http {{ {directive} server {{ listen 8080; }} }}", dir));
    }
}
