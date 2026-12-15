using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NginxSharp.Configuration;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class DynamicResolveTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task UpstreamFollowsDnsChanges()
    {
        await using var dns = FakeDns.Start(IPAddress.Loopback);
        int backend = TestConfig.FreePort();
        int front = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                resolver 127.0.0.1:{{dns.Port}} valid=1s ipv6=off;
                resolver_timeout 2s;
                upstream app { zone app 64k; server app.test:{{backend}} resolve; }
                server { listen 127.0.0.1:{{backend}}; return 200 "first"; }
                server { listen 127.0.0.2:{{backend}}; return 200 "second"; }
                server {
                    listen 127.0.0.1:{{front}};
                    add_header X-Upstream $upstream_addr;
                    location / { proxy_pass http://app; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(front);
        Assert.AreEqual("first", await PollAsync(client, "first"));

        dns.Address = IPAddress.Parse("127.0.0.2");
        Assert.AreEqual("second", await PollAsync(client, "second"));
        using HttpResponseMessage response = await client.GetAsync("/", Token);
        Assert.AreEqual($"127.0.0.2:{backend}", response.Headers.GetValues("X-Upstream").Single());
        Assert.IsGreaterThanOrEqualTo(2, dns.Queries);
    }

    [TestMethod]
    [DataRow("http { upstream app { server app.test:80 resolve; } }", "no resolver defined to resolve \"app.test\"")]
    [DataRow("http { resolver valid=5s; upstream app { server app.test:80 resolve; } }", "no name servers defined")]
    [DataRow("http { resolver 127.0.0.1 ipv6=maybe; upstream app { server app.test:80 resolve; } }", "invalid value \"ipv6=maybe\"")]
    [DataRow("stream { upstream app { server app.test:80 resolve; } server { listen 127.0.0.1:9000; proxy_pass app; } }", "no resolver defined")]
    public void ResolveRequiresAResolver(string config, string message)
    {
        using var dir = new TempDir();
        ConfigException error = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile("events {} " + config, dir));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void StreamUpstreamAcceptsResolvedServers()
    {
        using var dir = new TempDir();
        _ = TestConfig.Compile("""
            events {}
            stream {
                resolver 127.0.0.1 [::1]:5353 valid=10s;
                upstream app { server app.test:80 resolve; server 127.0.0.1:81 backup; }
                server { listen 127.0.0.1:9000; proxy_pass app; }
            }
            """, dir);
    }

    private async Task<string> PollAsync(HttpClient client, string expected)
    {
        string last = "";
        for (int i = 0; i < 100; i++)
        {
            using HttpResponseMessage response = await client.GetAsync("/", Token);
            last = await response.Content.ReadAsStringAsync(Token);
            if (last == expected)
            {
                return last;
            }

            await Task.Delay(100, Token);
        }

        return last;
    }

    /// <summary>Answers every A query with one address and a TTL of one second.</summary>
    private sealed class FakeDns : IAsyncDisposable
    {
        private readonly UdpClient _socket;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _queries;

        private FakeDns(UdpClient socket)
        {
            _socket = socket;
            _loop = ServeAsync();
        }

        public int Port => ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;

        public volatile IPAddress Address = IPAddress.Loopback;

        public int Queries => Volatile.Read(ref _queries);

        public static FakeDns Start(IPAddress address) => new(new UdpClient(new IPEndPoint(address, 0)));

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    UdpReceiveResult request = await _socket.ReceiveAsync(_stop.Token);
                    _ = Interlocked.Increment(ref _queries);
                    byte[] query = request.Buffer;
                    int end = 12;
                    while (query[end] != 0)
                    {
                        end += query[end] + 1;
                    }

                    int questionEnd = end + 5;
                    ushort type = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(end + 1));
                    byte[] address = Address.GetAddressBytes();
                    bool answer = type == 1;
                    byte[] response = new byte[questionEnd + (answer ? 16 : 0)];
                    query.AsSpan(0, questionEnd).CopyTo(response);
                    response[2] = 0x81; // QR, RD
                    response[3] = 0x80; // RA
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(6), answer ? (ushort)1 : (ushort)0);
                    if (answer)
                    {
                        Span<byte> record = response.AsSpan(questionEnd);
                        record[0] = 0xC0;
                        record[1] = 12; // pointer to the question name
                        BinaryPrimitives.WriteUInt16BigEndian(record[2..], 1);
                        BinaryPrimitives.WriteUInt16BigEndian(record[4..], 1);
                        BinaryPrimitives.WriteUInt32BigEndian(record[6..], 1);
                        BinaryPrimitives.WriteUInt16BigEndian(record[10..], 4);
                        address.CopyTo(record[12..]);
                    }

                    _ = await _socket.SendAsync(response, request.RemoteEndPoint, _stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _socket.Dispose();
            await _loop;
            _stop.Dispose();
        }
    }
}
