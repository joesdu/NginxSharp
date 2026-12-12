using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace NginxSharp.Tests.Server;

public class IntegrationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void SiteFiles(TempDir dir)
    {
        dir.Write("html/index.html", "<h1>home</h1>");
        dir.Write("html/app/index.html", "<h1>spa</h1>");
        dir.Write("html/style.css", new string('a', 4096));
        dir.Write("html/404.html", "custom not found");
        dir.Write("html/secret/data.txt", "classified");
        dir.Write("conf/htpasswd", "alice:{PLAIN}wonderland\n");
    }

    [Fact]
    public async Task ServesStaticFilesWithConditionalAndRangeRequests()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                include mime.types;
                access_log logs/access.log;
                server {
                    listen 127.0.0.1:{{port}};
                    root html;
                    location / { index index.html; }
                }
            }
            """, d =>
        {
            SiteFiles(d);
            d.Write("conf/mime.types", "types { text/html html; text/css css; }");
        });
        using var client = RunningServer.Client(port);

        var home = await client.GetAsync("/", Token);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Equal("<h1>home</h1>", await home.Content.ReadAsStringAsync(Token));
        Assert.Equal("text/html", home.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("NginxSharp", home.Headers.Server.ToString(), StringComparison.Ordinal);

        var etag = home.Headers.ETag!;
        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/index.html");
        conditional.Headers.IfNoneMatch.Add(etag);
        Assert.Equal(HttpStatusCode.NotModified, (await client.SendAsync(conditional, Token)).StatusCode);

        using var range = new HttpRequestMessage(HttpMethod.Get, "/style.css");
        range.Headers.Range = new RangeHeaderValue(10, 19);
        var partial = await client.SendAsync(range, Token);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("bytes 10-19/4096", partial.Content.Headers.ContentRange!.ToString());
        Assert.Equal(10, (await partial.Content.ReadAsByteArrayAsync(Token)).Length);

        var dir = await client.GetAsync("/app", Token);
        Assert.Equal(HttpStatusCode.MovedPermanently, dir.StatusCode);
        Assert.Equal($"http://127.0.0.1:{port}/app/", dir.Headers.Location!.ToString());

        var missing = await client.GetAsync("/missing.txt", Token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("<center><h1>404 Not Found</h1></center>", await missing.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RewriteReturnTryFilesAndErrorPages()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                server {
                    listen 127.0.0.1:{{port}};
                    root html;
                    error_page 404 /404.html;
                    rewrite ^/legacy/(.*)$ /modern/$1 permanent;

                    location /app/ { try_files $uri $uri/ /app/index.html; }
                    location /modern/ { return 200 "modern:$uri:$args"; }
                    location ~ ^/u/(?<name>[a-z]+)/(\d+)$ { return 200 "user=$name id=$2"; }
                    location /r/ { rewrite ^/r/(.*)$ /modern/$1?from=r last; }
                    location = /gone { return 410; }
                    location = /teapot { error_page 418 =200 /404.html; return 418; }
                    location /internal-only/ { internal; }
                    location = /if { if ($arg_x = "1") { return 200 "x is one"; } return 200 "x is not one"; }
                    location = /mapped { return 200 $mapped; }
                }
                map $http_x_tier $mapped { default "standard"; gold "premium"; ~^plat "platinum"; }
            }
            """, SiteFiles);
        using var client = RunningServer.Client(port);

        Assert.Equal("<h1>spa</h1>", await client.GetStringAsync("/app/some/deep/route", Token));

        var legacy = await client.GetAsync("/legacy/a?b=1", Token);
        Assert.Equal(HttpStatusCode.MovedPermanently, legacy.StatusCode);
        Assert.Equal($"http://127.0.0.1:{port}/modern/a?b=1", legacy.Headers.Location!.ToString());

        Assert.Equal("modern:/modern/x:from=r&q=2", await client.GetStringAsync("/r/x?q=2", Token));
        Assert.Equal("user=bob id=42", await client.GetStringAsync("/u/bob/42", Token));

        var notFound = await client.GetAsync("/nothing", Token);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Equal("custom not found", await notFound.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.Gone, (await client.GetAsync("/gone", Token)).StatusCode);
        var teapot = await client.GetAsync("/teapot", Token);
        Assert.Equal(HttpStatusCode.OK, teapot.StatusCode);
        Assert.Equal("custom not found", await teapot.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/internal-only/x", Token)).StatusCode);
        Assert.Equal("x is one", await client.GetStringAsync("/if?x=1", Token));
        Assert.Equal("x is not one", await client.GetStringAsync("/if?x=2", Token));

        using var gold = new HttpRequestMessage(HttpMethod.Get, "/mapped");
        gold.Headers.Add("X-Tier", "GOLD");
        Assert.Equal("premium", await (await client.SendAsync(gold, Token)).Content.ReadAsStringAsync(Token));
        using var plat = new HttpRequestMessage(HttpMethod.Get, "/mapped");
        plat.Headers.Add("X-Tier", "platinum-plus");
        Assert.Equal("platinum", await (await client.SendAsync(plat, Token)).Content.ReadAsStringAsync(Token));
        Assert.Equal("standard", await client.GetStringAsync("/mapped", Token));
    }

    [Fact]
    public async Task HeadersGzipAccessControlAndBodyLimits()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                include mime.types;
                access_log off;
                gzip on;
                gzip_types text/css;
                gzip_vary on;
                add_header X-Frame-Options DENY;
                server {
                    listen 127.0.0.1:{{port}};
                    root html;
                    client_max_body_size 10;
                    location / { expires 1h; }
                    location /api/ { add_header X-Api yes always; return 200 "api"; }
                    location /secret/ { auth_basic "Restricted"; auth_basic_user_file htpasswd; }
                    location /blocked/ { deny all; }
                    location /lan/ { allow 10.0.0.0/8; deny all; }
                    location /local/ { allow 127.0.0.1; deny all; return 200 "local ok"; }
                    location /upload { return 200 "uploaded"; }
                }
            }
            """, d =>
        {
            SiteFiles(d);
            d.Write("conf/mime.types", "types { text/html html; text/css css; text/plain txt; }");
        });
        using var client = RunningServer.Client(port);

        using var gzRequest = new HttpRequestMessage(HttpMethod.Get, "/style.css");
        gzRequest.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        var gz = await client.SendAsync(gzRequest, Token);
        Assert.Equal("gzip", Assert.Single(gz.Content.Headers.ContentEncoding));
        Assert.Contains("Accept-Encoding", gz.Headers.Vary);
        Assert.Equal("DENY", gz.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal(TimeSpan.FromHours(1), gz.Headers.CacheControl!.MaxAge);
        await using (var unzip = new GZipStream(await gz.Content.ReadAsStreamAsync(Token), CompressionMode.Decompress))
        using (var reader = new StreamReader(unzip))
        {
            Assert.Equal(new string('a', 4096), await reader.ReadToEndAsync(Token));
        }

        var plain = await client.GetAsync("/style.css", Token);
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(4096, plain.Content.Headers.ContentLength);

        var api = await client.GetAsync("/api/x", Token);
        Assert.True(api.Headers.Contains("X-Api"));
        Assert.False(api.Headers.Contains("X-Frame-Options"));

        var unauthorized = await client.GetAsync("/secret/data.txt", Token);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal("Basic realm=\"Restricted\"", unauthorized.Headers.WwwAuthenticate.ToString());
        using var authed = new HttpRequestMessage(HttpMethod.Get, "/secret/data.txt");
        authed.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:wonderland")));
        Assert.Equal("classified", await (await client.SendAsync(authed, Token)).Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/blocked/x", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/lan/x", Token)).StatusCode);
        Assert.Equal("local ok", await client.GetStringAsync("/local/x", Token));

        var tooLarge = await client.PostAsync("/upload", new StringContent(new string('x', 100)), Token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal("uploaded", await (await client.PostAsync("/upload", new StringContent("tiny"), Token)).Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task ProxiesToUpstreamsWithUriReplacementFailoverAndRedirectRewriting()
    {
        var front = TestConfig.FreePort();
        var back = TestConfig.FreePort();
        var dead = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                upstream backend {
                    server 127.0.0.1:{{dead}} max_fails=1 fail_timeout=30s;
                    server 127.0.0.1:{{back}};
                }
                server {
                    listen 127.0.0.1:{{front}};
                    location /api/ {
                        proxy_pass http://backend/v1/;
                        proxy_set_header X-Real-IP $remote_addr;
                        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
                        add_header X-Upstream-Status $upstream_status always;
                    }
                    location /raw/ { proxy_pass http://127.0.0.1:{{back}}; }
                    location /down/ { proxy_pass http://127.0.0.1:{{dead}}; }
                }
                server {
                    listen 127.0.0.1:{{back}};
                    location /v1/redirect { return 302 http://$host/v1/target; }
                    location /v1/echo-body { proxy_pass http://127.0.0.1:{{back}}/sink; }
                    location /sink { return 200 "len=$content_length"; }
                    location / { default_type text/plain; return 200 "uri=$request_uri host=$host xri=$http_x_real_ip xff=$http_x_forwarded_for conn=$http_connection"; }
                }
            }
            """);
        using var client = RunningServer.Client(front);

        var first = await client.GetAsync("/api/items/7?sort=asc", Token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("uri=/v1/items/7?sort=asc host=backend xri=127.0.0.1 xff=127.0.0.1 conn=close", await first.Content.ReadAsStringAsync(Token));

        var second = await client.GetAsync("/api/x", Token);
        Assert.Equal("200", second.Headers.GetValues("X-Upstream-Status").Single());

        Assert.Equal("uri=/raw/a%20b?c=1 host=127.0.0.1 xri= xff= conn=close", await client.GetStringAsync("/raw/a%20b?c=1", Token));

        var redirect = await client.GetAsync("/api/redirect", Token);
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        Assert.Equal("/api/target", redirect.Headers.Location!.ToString());

        var body = await client.PostAsync("/api/echo-body", new StringContent("12345"), Token);
        Assert.Equal("len=5", await body.Content.ReadAsStringAsync(Token));

        var down = await client.GetAsync("/down/x", Token);
        Assert.Equal(HttpStatusCode.BadGateway, down.StatusCode);
    }

    [Fact]
    public async Task ProxiesWebSockets()
    {
        var front = TestConfig.FreePort();
        var back = TestConfig.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{back}");
        await using var echo = builder.Build();
        echo.UseWebSockets();
        echo.Run(async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[1024];
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }

                await ws.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, CancellationToken.None);
            }
        });
        await echo.StartAsync(Token);

        await using var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                map $http_upgrade $connection_upgrade { default upgrade; '' close; }
                server {
                    listen 127.0.0.1:{{front}};
                    location /ws {
                        proxy_pass http://127.0.0.1:{{back}};
                        proxy_http_version 1.1;
                        proxy_set_header Upgrade $http_upgrade;
                        proxy_set_header Connection $connection_upgrade;
                    }
                }
            }
            """);

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{front}/ws"), Token);
        await ws.SendAsync(Encoding.UTF8.GetBytes("ping"), WebSocketMessageType.Text, true, Token);
        var buffer = new byte[64];
        var received = await ws.ReceiveAsync(buffer, Token);
        Assert.Equal("ping", Encoding.UTF8.GetString(buffer, 0, received.Count));
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Token);
        await echo.StopAsync(Token);
    }

    [Fact]
    public async Task ReloadAppliesNewConfigAndKeepsOldOneOnError()
    {
        var port = TestConfig.FreePort();
        var config = $$"""
            events {}
            http { access_log off; server { listen 127.0.0.1:{{port}}; location / { return 200 "v1"; } } }
            """;
        await using var server = await RunningServer.StartAsync(config);
        using var client = RunningServer.Client(port);
        Assert.Equal("v1", await client.GetStringAsync("/", Token));

        server.Dir.Write("conf/nginx.conf", config.Replace("\"v1\"", "\"v2\"", StringComparison.Ordinal));
        Assert.Null(await server.Host.ReloadAsync());
        Assert.Equal("v2", await client.GetStringAsync("/", Token));

        server.Dir.Write("conf/nginx.conf", "events {} http { bogus_directive; }");
        var error = await server.Host.ReloadAsync();
        Assert.NotNull(error);
        Assert.Contains("unknown directive \"bogus_directive\"", error, StringComparison.Ordinal);
        Assert.Equal("v2", await client.GetStringAsync("/", Token));

        var newPort = TestConfig.FreePort();
        server.Dir.Write("conf/nginx.conf", config.Replace(port.ToString(System.Globalization.CultureInfo.InvariantCulture), newPort.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        Assert.Null(await server.Host.ReloadAsync());
        using var newClient = RunningServer.Client(newPort);
        Assert.Equal("v1", await newClient.GetStringAsync("/", Token));
    }

    [Fact]
    public async Task WritesAccessLogInConfiguredFormat()
    {
        var port = TestConfig.FreePort();
        string logPath;
        await using (var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                log_format compact '$request_method $uri $status "$http_user_agent" $arg_q';
                server {
                    listen 127.0.0.1:{{port}};
                    access_log logs/compact.log compact;
                    location / { return 204; }
                }
            }
            """))
        {
            using var client = RunningServer.Client(port);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("tester/1.0");
            Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/hello?q=42", Token)).StatusCode);
            logPath = Path.Combine(server.Prefix, "logs", "compact.log");
            await server.Host.StopAsync(graceful: true);
            await server.Host.Current.AccessLogs.DisposeAsync();
            Assert.Equal("GET /hello 204 \"tester/1.0\" 42", (await File.ReadAllLinesAsync(logPath, Token)).Single());
        }
    }
}
