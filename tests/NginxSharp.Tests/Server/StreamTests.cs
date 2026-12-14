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
    public async Task UdpStreamProxiesFixedUpstream()
    {
        int upstreamPort = TestConfig.FreePort();
        int listenPort = TestConfig.FreePort();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task backend = UdpEchoAsync(upstreamPort, stop.Token);
        await Task.Delay(10, Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            stream {
                server {
                    listen 127.0.0.1:{{listenPort}} udp;
                    proxy_pass 127.0.0.1:{{upstreamPort}};
                }
            }
            """);

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Connect(IPAddress.Loopback, listenPort);
        byte[] request = Encoding.ASCII.GetBytes("stream udp");
        await client.SendAsync(request, Token);
        UdpReceiveResult response = await client.ReceiveAsync(Token);

        Assert.AreEqual("stream udp", Encoding.ASCII.GetString(response.Buffer));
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

    private static async Task UdpEchoAsync(int port, CancellationToken token)
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        try
        {
            UdpReceiveResult request = await listener.ReceiveAsync(token);
            await listener.SendAsync(request.Buffer, request.Buffer.Length, request.RemoteEndPoint);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}
