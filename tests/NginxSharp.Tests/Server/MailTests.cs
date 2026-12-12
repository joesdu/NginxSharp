using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class MailTests(TestContext testContext)
{
    private const string User = "fakeuser";
    private const string Password = "fakepass";
    private static readonly string Plain = Convert.ToBase64String(Encoding.ASCII.GetBytes($"\0{User}\0{Password}"));

    [TestMethod]
    [DataRow("listen 110; protocol pop3;")]
    [DataRow("listen 127.0.0.1:143; protocol imap; starttls on;")]
    [DataRow("listen 127.0.0.1:995 ssl; protocol pop3;")]
    [DataRow("listen 127.0.0.1:143; protocol unknown;")]
    public void RejectsUnsafeOrUnsupportedListeners(string directives)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<NginxSharp.Configuration.ConfigException>(() => TestConfig.Compile(
            "mail { auth_http localhost:19000/auth; server { " + directives + " } }", dir));
    }

    [TestMethod]
    public async Task ImplicitTlsAndHttpRunTogetherAcrossReload()
    {
        int port = TestConfig.FreePort();
        int web = TestConfig.FreePort();
        while (web == port)
        {
            web = TestConfig.FreePort();
        }

        string config = $$"""
            events {}
            http { server { listen 127.0.0.1:{{web}}; location / { return 200 web; } } }
            mail {
                auth_http localhost:19000/auth;
                ssl_certificate mail.crt;
                ssl_certificate_key mail.key;
                server { listen 127.0.0.1:{{port}} ssl; protocol pop3; }
            }
            """;
        await using RunningServer server = await RunningServer.StartAsync(config, dir => TlsTests.WriteSelfSigned(dir, "mail", "localhost"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;
        async Task<string?> GreetingAsync()
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            using var tls = new System.Net.Security.SslStream(client.GetStream(), false, (_, cert, _, _) => cert?.Subject == "CN=localhost");
            await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions { TargetHost = "localhost" }, token);
            using var reader = new StreamReader(tls);
            return await reader.ReadLineAsync(token);
        }

        Assert.StartsWith("+OK", await GreetingAsync(), StringComparison.Ordinal);
        _ = server.Dir.Write("conf/nginx.conf", config.Replace("protocol pop3", "protocol imap", StringComparison.Ordinal));
        Assert.IsNull(await server.Host.ReloadAsync());
        Assert.StartsWith("* OK", await GreetingAsync(), StringComparison.Ordinal);
        using HttpClient http = RunningServer.Client(web);
        Assert.AreEqual("web", await http.GetStringAsync("/", token));
    }

    [TestMethod]
    [DataRow("pop3", true)]
    [DataRow("pop3", false)]
    [DataRow("imap", true)]
    [DataRow("imap", false)]
    [DataRow("smtp", true)]
    [DataRow("smtp", false)]
    public async Task MailOnlyRelaysOnlyAfterHttpAuthorization(string protocol, bool allowed)
    {
        using var auth = new TcpListener(IPAddress.Loopback, 0);
        using var backend = new TcpListener(IPAddress.Loopback, 0);
        auth.Start();
        backend.Start();
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            mail {
                auth_http http://{{auth.LocalEndpoint}}/auth;
                server {
                    listen 127.0.0.1:{{port}};
                    protocol {{protocol}};
                    proxy on;
                    {{(protocol == "smtp" ? "proxy_smtp_auth on;" : "")}}
                }
            }
            """);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken token = deadline.Token;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        using var front = new Peer(client, token);
        switch (protocol)
        {
            case "pop3":
                await front.ExpectAsync("+OK");
                await front.SendAsync($"USER {User}");
                await front.ExpectAsync("+OK");
                await front.SendAsync($"PASS {Password}");
                break;
            case "imap":
                await front.ExpectAsync("* OK");
                await front.SendAsync($"T7 LOGIN {User} {Password}");
                break;
            case "smtp":
                await front.ExpectAsync("220 ");
                await front.SendAsync("EHLO client.test");
                string line;
                do
                {
                    line = await front.ReadAsync();
                } while (line.StartsWith("250-", StringComparison.Ordinal));
                Assert.StartsWith("250 ", line, StringComparison.Ordinal);
                await front.SendAsync($"AUTH PLAIN {Plain}");
                break;
        }

        await RespondToAuthAsync(auth, protocol, allowed, ((IPEndPoint)backend.LocalEndpoint).Port, token);
        if (!allowed)
        {
            await front.ExpectAsync(protocol switch { "pop3" => "-ERR", "imap" => "T7 NO", _ => "535 " });
            Assert.IsFalse(backend.Pending(), "Denied credentials reached the backend.");
            return;
        }

        using TcpClient upstream = await backend.AcceptTcpClientAsync(token);
        using var back = new Peer(upstream, token);
        switch (protocol)
        {
            case "pop3":
                await back.SendAsync("+OK ready");
                Assert.AreEqual($"USER {User}", await back.ReadAsync());
                await back.SendAsync("+OK user");
                Assert.AreEqual($"PASS {Password}", await back.ReadAsync());
                await back.SendAsync("+OK logged in");
                await front.ExpectAsync("+OK");
                break;
            case "imap":
                await back.SendAsync("* OK ready");
                string[] login = (await back.ReadAsync()).Split(' ');
                Assert.HasCount(4, login);
                Assert.AreEqual("LOGIN", login[1]);
                Assert.AreEqual(User, login[2].Trim('"'));
                Assert.AreEqual(Password, login[3].Trim('"'));
                await back.SendAsync($"{login[0]} OK logged in");
                await front.ExpectAsync("T7 OK");
                break;
            case "smtp":
                await back.SendAsync("220 backend.test ready");
                await back.ExpectAsync("EHLO ");
                await back.SendAsync("250-backend.test\r\n250 AUTH PLAIN");
                Assert.AreEqual($"AUTH PLAIN {Plain}", await back.ReadAsync());
                await back.SendAsync("235 authenticated");
                await front.ExpectAsync("235 ");
                break;
        }

        string command = protocol == "imap" ? "T8 NOOP" : "NOOP";
        string reply = protocol switch { "pop3" => "+OK backend", "imap" => "T8 OK backend", _ => "250 backend" };
        await front.SendAsync(command);
        Assert.AreEqual(command, await back.ReadAsync());
        await back.SendAsync(reply);
        Assert.AreEqual(reply, await front.ReadAsync());
    }

    private static async Task RespondToAuthAsync(TcpListener auth, string protocol, bool allowed, int port, CancellationToken token)
    {
        using TcpClient connection = await auth.AcceptTcpClientAsync(token);
        using var http = new Peer(connection, token);
        await http.ExpectAsync("GET /auth HTTP/1.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await http.ReadAsync() is { Length: > 0 } line)
        {
            string[] parts = line.Split(':', 2);
            headers.Add(parts[0], parts[1].Trim());
        }
        Assert.AreEqual(protocol, headers["Auth-Protocol"]);
        Assert.AreEqual(User, headers["Auth-User"]);
        Assert.AreEqual(Password, headers["Auth-Pass"]);
        string status = allowed ? "OK" : "Access denied";
        // Supply a valid target even for denial so a missing route cannot explain rejection.
        await http.SendAsync($"HTTP/1.1 200 OK\r\nAuth-Status: {status}\r\nAuth-Server: 127.0.0.1\r\n" +
            $"Auth-Port: {port}\r\nContent-Length: 0\r\nConnection: close\r\n");
    }

    private sealed class Peer(TcpClient client, CancellationToken token) : IDisposable
    {
        private readonly StreamReader _reader = new(client.GetStream(), Encoding.ASCII);

        public ValueTask SendAsync(string line) => client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), token);

        public async Task<string> ReadAsync() => await _reader.ReadLineAsync(token) ?? throw new EndOfStreamException();

        public async Task ExpectAsync(string prefix) => Assert.StartsWith(prefix, await ReadAsync(), StringComparison.Ordinal);

        public void Dispose() => _reader.Dispose();
    }
}
