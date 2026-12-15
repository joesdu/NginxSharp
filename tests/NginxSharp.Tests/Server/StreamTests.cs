using System.Net;
using System.Net.Sockets;
using System.Text;
using NginxSharp.Configuration;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class StreamTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task TcpStreamProxiesFixedUpstream()
    {
        int upstreamPort = TestConfig.FreePort();
        int listenPort = TestConfig.FreePort();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task backend = TcpEchoAsync(upstreamPort, stop.Token);
        await Task.Delay(10, Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            stream {
                server {
                    listen 127.0.0.1:{{listenPort}};
                    proxy_pass 127.0.0.1:{{upstreamPort}};
                }
            }
            """);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, listenPort, Token);
        await using NetworkStream stream = client.GetStream();
        byte[] request = Encoding.ASCII.GetBytes("stream tcp");
        await stream.WriteAsync(request, Token);
        byte[] response = new byte[request.Length];
        int read = 0;
        while (read < response.Length)
        {
            read += await stream.ReadAsync(response.AsMemory(read), Token);
        }

        Assert.AreEqual("stream tcp", Encoding.ASCII.GetString(response));
        await stop.CancelAsync();
        await backend;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UdpStreamProxiesFixedOrNamedUpstream(bool named)
    {
        using var backend = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        string endpoint = backend.Client.LocalEndPoint!.ToString()!;
        string group = named ? $"upstream dns {{ server 127.0.0.1:1 down; server {endpoint} backup; }}" : "";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        int listenPort;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            listenPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            stream {
                {{group}}
                server {
                    listen 127.0.0.1:{{listenPort}} udp;
                    proxy_pass {{(named ? "dns" : endpoint)}};
                }
            }
            """);

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Connect(IPAddress.Loopback, listenPort);
        byte[] request = Encoding.ASCII.GetBytes("stream udp");
        await client.SendAsync(request, Token);
        UdpReceiveResult packet = await backend.ReceiveAsync(stop.Token);
        await backend.SendAsync(packet.Buffer, packet.RemoteEndPoint, stop.Token);
        UdpReceiveResult response = await client.ReceiveAsync(stop.Token);
        Assert.AreEqual("stream udp", Encoding.ASCII.GetString(response.Buffer));
    }

    [TestMethod]
    public async Task TcpStreamUsesNamedUpstreamGroup()
    {
        int upstreamPort = TestConfig.FreePort();
        int listenPort = TestConfig.FreePort();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task backend = TcpEchoAsync(upstreamPort, stop.Token);
        await Task.Delay(10, Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            stream {
                upstream stream_backend {
                    server 127.0.0.1:{{upstreamPort}};
                }
                server {
                    listen 127.0.0.1:{{listenPort}};
                    proxy_pass stream_backend;
                }
            }
            """);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, listenPort, Token);
        await using NetworkStream stream = client.GetStream();
        byte[] request = Encoding.ASCII.GetBytes("named stream tcp");
        await stream.WriteAsync(request, Token);
        byte[] response = new byte[request.Length];
        await stream.ReadExactlyAsync(response, Token);
        Assert.AreEqual("named stream tcp", Encoding.ASCII.GetString(response));
        await stop.CancelAsync();
        await backend;
    }

    [TestMethod]
    public void StreamRequiresFixedProxyEndpoint()
    {
        using var dir = new TempDir();
        Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile("stream { server { listen 12345; } }", dir));
        Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile("stream { server { listen 12345; proxy_pass $upstream; } }", dir));
    }

    private static async Task TcpEchoAsync(int port, CancellationToken token)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(token);
            await using NetworkStream stream = client.GetStream();
            byte[] buffer = new byte[64 * 1024];
            int count = await stream.ReadAsync(buffer, token);
            await stream.WriteAsync(buffer.AsMemory(0, count), token);
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    [DataRow("server localhost;")]
    [DataRow("server 127.0.0.1:9000; ip_hash;")]
    [DataRow("server 127.0.0.1:9000 resolve;")]
    [DataRow("server 127.0.0.1:9000; health_check;")]
    public void StreamRejectsUnsupportedGroupSettings(string settings)
    {
        using var dir = new TempDir();
        Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($$"""
            stream { upstream pool { {{settings}} } server { listen 127.0.0.1:12345; proxy_pass pool; } }
            """, dir));
    }

    [TestMethod]
    [DataRow("", 9001)]
    [DataRow("least_conn;", 9002)]
    public async Task NamedGroupHonorsWeightAndActiveConnections(string method, int nextPort)
    {
        using var dir = new TempDir();
        await using var config = TestConfig.Compile($$"""
            stream {
                upstream backend { {{method}} server 127.0.0.1:9001 weight=4; server 127.0.0.1:9002; }
                server { listen 127.0.0.1:12345; proxy_pass backend; }
            }
            """, dir);
        var group = config.Stream!.Servers[0].ProxyPass.Upstream!;
        var first = group.SelectStream()!;
        var next = group.SelectStream()!;
        Assert.AreEqual(9001, first.Port);
        Assert.AreEqual(nextPort, next.Port);
        first.Release(false);
        next.Release(false);
    }

    [TestMethod]
    public async Task StreamFailsOverAndReloadsGroupForNewConnectionsOnly()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        int front = TestConfig.FreePort();
        int unavailable = TestConfig.FreePort();
        string Config(EndPoint backup) => $$"""
            events {}
            http { upstream pool { server 127.0.0.1:80; } }
            stream {
                server { listen 127.0.0.1:{{front}}; proxy_pass pool; }
                upstream pool { least_conn; server 127.0.0.1:{{unavailable}} max_fails=1; server {{backup}} backup; }
            }
            """;
        await using RunningServer server = await RunningServer.StartAsync(Config(first.LocalEndpoint));
        using var a = new TcpClient();
        await a.ConnectAsync(IPAddress.Loopback, front, stop.Token);
        using TcpClient oldPeer = await first.AcceptTcpClientAsync(stop.Token);
        _ = server.Dir.Write("conf/nginx.conf", Config(second.LocalEndpoint));
        Assert.IsNull(await server.Host.ReloadAsync());
        using var b = new TcpClient();
        await b.ConnectAsync(IPAddress.Loopback, front, stop.Token);
        using TcpClient newPeer = await second.AcceptTcpClientAsync(stop.Token);
        await oldPeer.GetStream().WriteAsync("A"u8.ToArray(), stop.Token);
        await newPeer.GetStream().WriteAsync("B"u8.ToArray(), stop.Token);
        byte[] result = new byte[2];
        await a.GetStream().ReadExactlyAsync(result.AsMemory(0, 1), stop.Token);
        await b.GetStream().ReadExactlyAsync(result.AsMemory(1), stop.Token);
        Assert.AreEqual("AB", Encoding.ASCII.GetString(result));
    }
}
