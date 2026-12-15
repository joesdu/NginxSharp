using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NginxSharp.Configuration;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class FastCgiTests(TestContext testContext)
{
    [TestMethod]
    [DataRow("uwsgi_pass missing;")]
    [DataRow("fastcgi_pass 127.0.0.1:9000; fastcgi_next_upstream sometimes;")]
    [DataRow("fastcgi_pass unix:;")]
    [DataRow("uwsgi_pass localhost:3031; fastcgi_pass localhost:9000;")]
    [DataRow("uwsgi_pass localhost:3031; proxy_pass http://localhost;")]
    [DataRow("fastcgi_param A b bad;")]
    [DataRow("uwsgi_read_timeout 0;")]
    public void InvalidGatewaySettingsFailCompilation(string directives)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($$"""
            http { server { listen 8080; location / { {{directives}} } } }
            """, dir));
    }

    [TestMethod]
    [DataRow("HTTP/1.1 201 Created\r\nContent-Length: 2\r\nConnection: X-Private\r\nX-Private: secret\r\n\r\nok", 201)]
    [DataRow("Status: 200 OK\r\nContent-Length: 10\r\n\r\nshort", 0)]
    public async Task UwsgiUsesNamedGroupAndFramesPost(string reply, int status)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                upstream app { server 127.0.0.1:1 down; server {{listener.LocalEndpoint}}; }
                uwsgi_param PATH_INFO $uri;
                uwsgi_param OMIT $arg_optional if_not_empty;
                server { listen 127.0.0.1:{{port}}; location / { uwsgi_pass app; } }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        using var body = new StringContent("abc");
        Task<HttpResponseMessage> pending = client.PostAsync("/test", body, token);
        using (TcpClient peer = await listener.AcceptTcpClientAsync(token))
        {
            NetworkStream stream = peer.GetStream();
            byte[] header = new byte[4];
            await stream.ReadExactlyAsync(header, token);
            Assert.AreEqual(0, header[0] | header[3]);
            byte[] request = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1)) + 3];
            await stream.ReadExactlyAsync(request, token);
            CollectionAssert.AreEqual("\u0009\0PATH_INFO\u0005\0/test\u000e\0CONTENT_LENGTH\u0001\u00003abc"u8.ToArray(), request);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), token);
        }

        if (status == 0)
        {
            // Streaming had started: a short body can only end in a broken connection.
            _ = await Assert.ThrowsAsync<HttpRequestException>(() => pending);
            return;
        }

        using HttpResponseMessage response = await pending;
        Assert.AreEqual(status, (int)response.StatusCode);
        Assert.IsFalse(response.Headers.Contains("X-Private"));
        if (status == 201) Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(token));
    }

    [TestMethod]
    public async Task ForwardsRequestAndParsesResponderResponse()
    {
        CancellationToken token = testContext.CancellationToken;
        int backendPort = TestConfig.FreePort();
        int frontPort = TestConfig.FreePort();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task backend = ServeAsync(backendPort, stop.Token);
        await Task.Delay(10, token);

        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                server {
                    listen 127.0.0.1:{{frontPort}};
                    location / {
                        fastcgi_param REQUEST_URI $request_uri;
                        fastcgi_pass 127.0.0.1:{{backendPort}};
                    }
                }
            }
            """);

        using HttpClient client = RunningServer.Client(frontPort);
        using HttpResponseMessage response = await client.GetAsync("/hello?name=test", token);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("yes", Assert.ContainsSingle(response.Headers.GetValues("X-Fcgi")));
        Assert.AreEqual("hello", await response.Content.ReadAsStringAsync(token));

        await stop.CancelAsync();
        await backend;
    }

    private static async Task ServeAsync(int port, CancellationToken token)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(token);
            await using NetworkStream stream = client.GetStream();
            byte[] header = new byte[8];
            bool end = false;
            while (!end)
            {
                await ReadExactAsync(stream, header, token);
                ushort length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                byte type = header[1];
                if (length > 0)
                {
                    await ReadExactAsync(stream, new byte[length], token);
                }

                int padding = header[6];
                if (padding > 0)
                {
                    await ReadExactAsync(stream, new byte[padding], token);
                }

                end = type == 5 && length == 0;
            }

            byte[] body = Encoding.ASCII.GetBytes("Status: 201 Created\r\nX-Fcgi: yes\r\n\r\nhello");
            await WriteRecordAsync(stream, 6, body, token);
            await WriteRecordAsync(stream, 6, [], token);
            await WriteRecordAsync(stream, 3, new byte[8], token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(offset), token);
            if (count == 0)
            {
                throw new EndOfStreamException();
            }

            offset += count;
        }
    }

    private static async Task WriteRecordAsync(NetworkStream stream, byte type, byte[] body, CancellationToken token)
    {
        byte[] header = new byte[8];
        header[0] = 1;
        header[1] = type;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)body.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);
    }
}
