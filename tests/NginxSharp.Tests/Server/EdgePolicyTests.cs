using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class EdgePolicyTests(TestContext testContext)
{
    [TestMethod]
    public async Task GeoChecksProxySourceAndLimitsRestoredClientsIndependently()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                geo $proxy_protocol_addr $allowed { default 0; 192.0.2.0/24 1; }
                limit_req_zone $binary_remote_addr zone=login:1m rate=1r/m;
                server {
                    listen 127.0.0.1:{{port}} proxy_protocol;
                    set_real_ip_from 127.0.0.1;
                    real_ip_header proxy_protocol;
                    if ($allowed = 0) { return 403; }
                    location / { root html; limit_req zone=login; limit_req_status 429; }
                }
            }
            """, dir => dir.Write("html/login", "ok"));

        async Task<string> RequestAsync(string source)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            using NetworkStream stream = client.GetStream();
            string request = $"PROXY TCP4 {source} 127.0.0.1 50000 {port}\r\nGET /login HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
            using var reader = new StreamReader(stream);
            return await reader.ReadLineAsync(timeout.Token) ?? "";
        }

        Assert.StartsWith("HTTP/1.1 403", await RequestAsync("198.51.100.1"));
        Assert.StartsWith("HTTP/1.1 200", await RequestAsync("192.0.2.1"));
        Assert.StartsWith("HTTP/1.1 429", await RequestAsync("192.0.2.1"));
        Assert.StartsWith("HTTP/1.1 200", await RequestAsync("192.0.2.2"));
    }
}
