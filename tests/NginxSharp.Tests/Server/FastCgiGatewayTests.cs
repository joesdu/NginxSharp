using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class FastCgiGatewayTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task KeepConnReusesOneConnectionOverUnixSocket()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nxs-{Guid.NewGuid():N}"[..16] + ".sock").Replace('\\', '/');
        await using var backend = FcgiBackend.Start(new UnixDomainSocketEndPoint(path), Ok);
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                upstream php { server unix:{{path}}; keepalive 2; }
                server {
                    listen 127.0.0.1:{{port}};
                    add_header X-Upstream $upstream_addr;
                    location / { fastcgi_pass php; fastcgi_keep_conn on; fastcgi_param REQUEST_URI $request_uri; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage response = await client.GetAsync($"/n{i}", Token);
            Assert.AreEqual($"ok /n{i}", await response.Content.ReadAsStringAsync(Token));
            Assert.AreEqual("unix:" + path, response.Headers.GetValues("X-Upstream").Single());
        }

        Assert.AreEqual(1, backend.Connections);
        Assert.IsTrue(backend.KeepFlags.All(k => k));
    }

    [TestMethod]
    public async Task RetriesNextServerOnErrorsAndConfiguredStatuses()
    {
        int failing = TestConfig.FreePort();
        int healthy = TestConfig.FreePort();
        await using var busy = FcgiBackend.Start(new IPEndPoint(IPAddress.Loopback, failing), (request, stream, token) =>
            Reply(stream, "Status: 503 Busy\r\nContent-Length: 4\r\n\r\nbusy", token));
        await using var backend = FcgiBackend.Start(new IPEndPoint(IPAddress.Loopback, healthy), Ok);
        int port = TestConfig.FreePort();
        int closed = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                upstream down { server 127.0.0.1:{{closed}}; server 127.0.0.1:{{healthy}} backup; }
                upstream busy { server 127.0.0.1:{{failing}} max_fails=0; server 127.0.0.1:{{healthy}} backup; }
                server {
                    listen 127.0.0.1:{{port}};
                    add_header X-Status $upstream_status;
                    fastcgi_param REQUEST_URI $request_uri;
                    location /down { fastcgi_pass down; }
                    location /busy { fastcgi_pass busy; fastcgi_next_upstream error http_503; }
                    location /off { fastcgi_pass busy; fastcgi_next_upstream off; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);

        using (HttpResponseMessage response = await client.GetAsync("/down", Token))
        {
            Assert.AreEqual("ok /down", await response.Content.ReadAsStringAsync(Token));
            Assert.AreEqual("502, 200", response.Headers.GetValues("X-Status").Single());
        }

        using (HttpResponseMessage response = await client.GetAsync("/busy", Token))
        {
            Assert.AreEqual("ok /busy", await response.Content.ReadAsStringAsync(Token));
            Assert.AreEqual("503, 200", response.Headers.GetValues("X-Status").Single());
        }

        // A POST already sent is not repeated without non_idempotent; the buffered body still reaches the server.
        using (var body = new StringContent("payload"))
        using (HttpResponseMessage response = await client.PostAsync("/busy", body, Token))
        {
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.AreEqual("payload", busy.LastBody);
        }

        using (HttpResponseMessage response = await client.GetAsync("/off", Token))
        {
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
    }

    [TestMethod]
    public async Task StreamsTheResponseAndAbortsOnTruncation()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int upstream = TestConfig.FreePort();
        await using var backend = FcgiBackend.Start(new IPEndPoint(IPAddress.Loopback, upstream), async (request, stream, token) =>
        {
            await WriteRecordAsync(stream, 6, Encoding.ASCII.GetBytes("Content-Type: text/plain\r\n\r\nfirst;"), token);
            if (request.Params["REQUEST_URI"] == "/cut")
            {
                return;
            }

            await release.Task.WaitAsync(token);
            await WriteRecordAsync(stream, 6, "second"u8.ToArray(), token);
            await WriteRecordAsync(stream, 6, [], token);
            await WriteRecordAsync(stream, 3, new byte[8], token);
        }, closeAfterHandler: true);
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                server {
                    listen 127.0.0.1:{{port}};
                    location / { fastcgi_pass 127.0.0.1:{{upstream}}; fastcgi_param REQUEST_URI $request_uri; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        using (HttpResponseMessage response = await client.GetAsync("/stream", HttpCompletionOption.ResponseHeadersRead, Token))
        {
            Stream body = await response.Content.ReadAsStreamAsync(Token);
            byte[] first = new byte[6];
            await body.ReadExactlyAsync(first, Token);
            Assert.AreEqual("first;", Encoding.ASCII.GetString(first));
            release.SetResult();
            Assert.AreEqual("second", await new StreamReader(body).ReadToEndAsync(Token));
        }

        _ = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync("/cut", Token));
    }

    private static Task Ok(FcgiRequest request, NetworkStream stream, CancellationToken token)
    {
        string body = "ok " + request.Params.GetValueOrDefault("REQUEST_URI");
        return Reply(stream, $"Content-Length: {body.Length}\r\n\r\n{body}", token);
    }

    private static async Task Reply(NetworkStream stream, string stdout, CancellationToken token)
    {
        await WriteRecordAsync(stream, 6, Encoding.ASCII.GetBytes(stdout), token);
        await WriteRecordAsync(stream, 6, [], token);
        await WriteRecordAsync(stream, 3, new byte[8], token);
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

    private sealed record FcgiRequest(Dictionary<string, string> Params, byte[] Body, bool Keep);

    /// <summary>A FastCGI responder that honours FCGI_KEEP_CONN and serves any number of connections.</summary>
    private sealed class FcgiBackend : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<FcgiRequest, NetworkStream, CancellationToken, Task> _handler;
        private readonly bool _closeAfterHandler;
        private readonly string? _path;
        private Task _loop = Task.CompletedTask;
        private int _connections;

        private FcgiBackend(Socket listener, Func<FcgiRequest, NetworkStream, CancellationToken, Task> handler, bool closeAfterHandler, string? path)
        {
            _listener = listener;
            _handler = handler;
            _closeAfterHandler = closeAfterHandler;
            _path = path;
        }

        public int Connections => Volatile.Read(ref _connections);

        public ConcurrentQueue<bool> KeepFlags { get; } = new();

        public string? LastBody { get; private set; }

        public static FcgiBackend Start(EndPoint endpoint, Func<FcgiRequest, NetworkStream, CancellationToken, Task> handler, bool closeAfterHandler = false)
        {
            string? path = (endpoint as UnixDomainSocketEndPoint)?.ToString();
            Socket socket = endpoint is UnixDomainSocketEndPoint
                ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(endpoint);
            socket.Listen(16);
            var backend = new FcgiBackend(socket, handler, closeAfterHandler, path);
            backend._loop = backend.AcceptAsync();
            return backend;
        }

        private async Task AcceptAsync()
        {
            List<Task> sessions = [];
            try
            {
                while (true)
                {
                    Socket client = await _listener.AcceptAsync(_stop.Token);
                    _ = Interlocked.Increment(ref _connections);
                    sessions.Add(ServeAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }

            await Task.WhenAll(sessions);
        }

        private async Task ServeAsync(Socket client)
        {
            CancellationToken token = _stop.Token;
            await using var stream = new NetworkStream(client, ownsSocket: true);
            try
            {
                while (await ReadRequestAsync(stream, token) is { } request)
                {
                    KeepFlags.Enqueue(request.Keep);
                    LastBody = Encoding.ASCII.GetString(request.Body);
                    await _handler(request, stream, token);
                    if (!request.Keep || _closeAfterHandler)
                    {
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
            }
        }

        private static async Task<FcgiRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
        {
            var parameters = new Dictionary<string, string>();
            using var body = new MemoryStream();
            using var pairs = new MemoryStream();
            bool keep = false;
            byte[] header = new byte[8];
            while (true)
            {
                int first = await stream.ReadAsync(header.AsMemory(0, 1), token);
                if (first == 0)
                {
                    return null;
                }

                await stream.ReadExactlyAsync(header.AsMemory(1), token);
                byte[] content = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4))];
                await stream.ReadExactlyAsync(content, token);
                await stream.ReadExactlyAsync(new byte[header[6]], token);
                switch (header[1])
                {
                    case 1:
                        keep = (content[2] & 1) != 0;
                        break;
                    case 4 when content.Length > 0:
                        pairs.Write(content);
                        break;
                    case 4:
                        Decode(pairs.ToArray(), parameters);
                        break;
                    case 5 when content.Length > 0:
                        body.Write(content);
                        break;
                    case 5:
                        return new FcgiRequest(parameters, body.ToArray(), keep);
                }
            }
        }

        private static void Decode(byte[] data, Dictionary<string, string> parameters)
        {
            int offset = 0;
            int Length()
            {
                if (data[offset] < 128)
                {
                    return data[offset++];
                }

                int value = (int)(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset)) & 0x7FFFFFFF);
                offset += 4;
                return value;
            }

            while (offset < data.Length)
            {
                int name = Length();
                int value = Length();
                parameters[Encoding.UTF8.GetString(data, offset, name)] = Encoding.UTF8.GetString(data, offset + name, value);
                offset += name + value;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Dispose();
            await _loop;
            _stop.Dispose();
            if (_path is not null)
            {
                File.Delete(_path);
            }
        }
    }
}
