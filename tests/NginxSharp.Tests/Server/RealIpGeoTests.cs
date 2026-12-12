using System.Net;
using System.Net.Sockets;
using System.Text;
using NginxSharp.Configuration;

namespace NginxSharp.Tests.Server;

public class RealIpGeoTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RealIpSelectsTrustedHopsBeforeRewriteAndAccess()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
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
        using var client = RunningServer.Client(port);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1, 198.51.100.2:9876, 10.1.2.3");
        client.DefaultRequestHeaders.Add("X-Client", "[2001:db8::1]:8443");
        Assert.Equal("198.51.100.2|198.51.100.2|9876|127.0.0.1|", await client.GetStringAsync("/", Token));
        Assert.Equal("10.1.2.3", await client.GetStringAsync("/last", Token));
        Assert.Equal("127.0.0.1", await client.GetStringAsync("/untrusted", Token));
        Assert.Equal("2001:db8::1|8443", await client.GetStringAsync("/custom", Token));
        using var denied = await client.GetAsync("/private", Token);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1, invalid");
        Assert.Equal("127.0.0.1", await client.GetStringAsync("/last", Token));
    }

    [Fact]
    public async Task GeoUsesLongestPrefixIncludesAndExplicitSource()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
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
        using var client = RunningServer.Client(port);
        Assert.Equal("other|no|unknown", await client.GetStringAsync("/?ip=192.0.2.1", Token));
        client.DefaultRequestHeaders.Add("X-Real-IP", "10.1.2.4");
        Assert.Equal("local|yes|v6", await client.GetStringAsync("/?ip=2001:db8::7", Token));
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-Real-IP", "10.1.2.3");
        Assert.Equal("exact|no|invalid", await client.GetStringAsync("/?ip=bad", Token));
    }

    [Fact]
    public async Task LimitKeysUseEffectiveAddressOnEachRequest()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {} http {
                limit_req_zone $binary_remote_addr zone=ip:32k rate=1r/m;
                server {
                    listen 127.0.0.1:{{port}};
                    location / { set_real_ip_from 127.0.0.1; limit_req zone=ip; root html; }
                }
            }
            """, dir => dir.Write("html/file.txt", "ok"));
        using var client = RunningServer.Client(port);
        client.DefaultRequestHeaders.Add("X-Real-IP", "192.0.2.1");
        Assert.Equal("ok", await client.GetStringAsync("/file.txt", Token));
        using var rejected = await client.GetAsync("/file.txt", Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-Real-IP", "192.0.2.2");
        Assert.Equal("ok", await client.GetStringAsync("/file.txt", Token));
    }

    [Fact]
    public async Task ProxyProtocolPreservesOriginalPeer()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {} http { server {
                listen 127.0.0.1:{{port}} proxy_protocol;
                set_real_ip_from 127.0.0.1;
                real_ip_header proxy_protocol;
                return 200 "$remote_addr|$remote_port|$proxy_protocol_addr|$proxy_protocol_port|$realip_remote_addr|$realip_remote_port";
            } }
            """);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, Token);
        var original = Assert.IsType<IPEndPoint>(client.Client.LocalEndPoint);
        using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"PROXY TCP4 192.0.2.8 127.0.0.1 12345 {port}\r\nGET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"), Token);
        using var reader = new StreamReader(stream);
        Assert.Contains($"192.0.2.8|12345|192.0.2.8|12345|127.0.0.1|{original.Port}", await reader.ReadToEndAsync(Token), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("geo $country { 10.0.0.0/33 invalid; }")]
    [InlineData("set_real_ip_from 127.1;")]
    [InlineData("real_ip_recursive maybe;")]
    public void InvalidSettingsFailAtLoad(string directive)
    {
        using var dir = new TempDir();
        Assert.Throws<ConfigException>(() => TestConfig.Compile($"events {{}} http {{ {directive} server {{ listen 8080; }} }}", dir));
    }
}
