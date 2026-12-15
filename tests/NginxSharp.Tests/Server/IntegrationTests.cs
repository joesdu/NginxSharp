using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class IntegrationTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task CustomServerSignatureIsInheritedAndEscapedOnErrorPages()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http {
                server_tokens Apple;
                server {
                    listen 127.0.0.1:{{port}};
                    location / { return 200 ok; }
                    location /missing { server_tokens "A & B"; return 404; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        using HttpResponseMessage success = await client.GetAsync("/", Token);
        Assert.AreEqual("Apple", Assert.ContainsSingle(success.Headers.GetValues("Server")));
        using HttpResponseMessage missing = await client.GetAsync("/missing", Token);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.AreEqual("A & B", missing.Headers.Server.ToString());
        Assert.Contains("<center>A &amp; B</center>", await missing.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ServesStubStatusMetrics()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server {
                listen 127.0.0.1:{{port}};
                location /status { stub_status; }
            } }
            """);
        using HttpClient client = RunningServer.Client(port);
        string body = await client.GetStringAsync("/status", Token);
        Assert.Contains("Active connections:", body, StringComparison.Ordinal);
        Assert.Contains("server accepts handled requests", body, StringComparison.Ordinal);
        Assert.Contains("Reading: 0 Writing:", body, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task PrometheusIsOptInAccessControlledAndSurvivesReload()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http {
                limit_req_zone $binary_remote_addr zone=login:32k rate=1r/m;
                server {
                    listen 127.0.0.1:{{port}};
                    location = /stats { prometheus_metrics; allow 127.0.0.1; deny all; }
                    location = /private { prometheus_metrics; deny all; }
                    location = /login { limit_req zone=login; deny all; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        using HttpResponseMessage missing = await client.GetAsync("/metrics", Token);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        using HttpResponseMessage denied = await client.GetAsync("/private", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using HttpResponseMessage first = await client.GetAsync("/login", Token);
        using HttpResponseMessage limited = await client.GetAsync("/login", Token);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, limited.StatusCode);
        Assert.IsNull(await server.Host.ReloadAsync());
        using HttpResponseMessage scrape = await client.GetAsync("/stats", Token);
        Assert.AreEqual("text/plain; version=0.0.4; charset=utf-8", scrape.Content.Headers.ContentType!.ToString());
        Assert.IsTrue(scrape.Headers.CacheControl!.NoStore);
        string text = await scrape.Content.ReadAsStringAsync(Token);
        Assert.Contains("# TYPE nginxsharp_http_requests_total counter\nnginxsharp_http_requests_total 5\n", text, StringComparison.Ordinal);
        Assert.Contains("nginxsharp_limit_req_rejected_total 1\n", text, StringComparison.Ordinal);
        Assert.Contains("nginxsharp_http_responses_total{status=\"4xx\"} 3\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/login", text, StringComparison.Ordinal);
        using var head = new HttpRequestMessage(HttpMethod.Head, "/stats");
        using HttpResponseMessage headers = await client.SendAsync(head, Token);
        Assert.AreEqual(HttpStatusCode.OK, headers.StatusCode);
        Assert.IsEmpty(await headers.Content.ReadAsByteArrayAsync(Token));
        using HttpResponseMessage post = await client.PostAsync("/stats", null, Token);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [TestMethod]
    [DataRow("stub_status;")]
    [DataRow("proxy_pass http://127.0.0.1:8081;")]
    [DataRow("prometheus_metrics;")]
    public void RejectsConflictingMetricsHandlers(string other)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<NginxSharp.Configuration.ConfigException>(() => TestConfig.Compile(
            $$"""events {} http { server { location / { prometheus_metrics; {{other}} } } }""", dir));
    }

    [TestMethod]
    public async Task ActiveHealthCheckMarksFailedPeerUnavailable()
    {
        int front = TestConfig.FreePort();
        int backend = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{backend}");
        await using WebApplication app = builder.Build();
        int health = 503;
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = ctx.Request.Path == "/health" ? Volatile.Read(ref health) : 200;
            return Task.CompletedTask;
        });
        await app.StartAsync(Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http {
                upstream unchecked { server 127.0.0.1:{{backend}}; }
                upstream backend {
                    server 127.0.0.1:{{backend}};
                    health_check interval=50ms timeout=1s uri=/health status=204;
                }
                server {
                    listen 127.0.0.1:{{front}};
                    location / { proxy_pass http://backend; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(front);
        async Task ExpectAsync(HttpStatusCode expected)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                using HttpResponseMessage response = await client.GetAsync("/", deadline.Token);
                if (response.StatusCode == expected)
                {
                    return;
                }
                await Task.Delay(20, deadline.Token);
            }
        }
        await ExpectAsync(HttpStatusCode.BadGateway);
        Volatile.Write(ref health, 204);
        await ExpectAsync(HttpStatusCode.OK);
    }

    private static void SiteFiles(TempDir dir)
    {
        _ = dir.Write("html/index.html", "<h1>home</h1>");
        _ = dir.Write("html/app/index.html", "<h1>spa</h1>");
        _ = dir.Write("html/style.css", new string('a', 4096));
        _ = dir.Write("html/404.html", "custom not found");
        _ = dir.Write("html/secret/data.txt", "classified");
        _ = dir.Write("conf/htpasswd", "alice:{PLAIN}wonderland\n");
    }

    [TestMethod]
    public async Task ServesStaticFilesWithConditionalAndRangeRequests()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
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
            _ = d.Write("conf/mime.types", "types { text/html html; text/css css; }");
        });
        using HttpClient client = RunningServer.Client(port);

        HttpResponseMessage home = await client.GetAsync("/", Token);
        Assert.AreEqual(HttpStatusCode.OK, home.StatusCode);
        Assert.AreEqual("<h1>home</h1>", await home.Content.ReadAsStringAsync(Token));
        Assert.AreEqual("text/html", home.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("NginxSharp", home.Headers.Server.ToString(), StringComparison.Ordinal);

        EntityTagHeaderValue etag = home.Headers.ETag!;
        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/index.html");
        conditional.Headers.IfNoneMatch.Add(etag);
        Assert.AreEqual(HttpStatusCode.NotModified, (await client.SendAsync(conditional, Token)).StatusCode);

        using var range = new HttpRequestMessage(HttpMethod.Get, "/style.css");
        range.Headers.Range = new RangeHeaderValue(10, 19);
        HttpResponseMessage partial = await client.SendAsync(range, Token);
        Assert.AreEqual(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.AreEqual("bytes 10-19/4096", partial.Content.Headers.ContentRange!.ToString());
        Assert.AreEqual(10, (await partial.Content.ReadAsByteArrayAsync(Token)).Length);

        HttpResponseMessage dir = await client.GetAsync("/app", Token);
        Assert.AreEqual(HttpStatusCode.MovedPermanently, dir.StatusCode);
        Assert.AreEqual($"http://127.0.0.1:{port}/app/", dir.Headers.Location!.ToString());

        HttpResponseMessage missing = await client.GetAsync("/missing.txt", Token);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("<center><h1>404 Not Found</h1></center>", await missing.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task RewriteReturnTryFilesAndErrorPages()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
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
        using HttpClient client = RunningServer.Client(port);

        Assert.AreEqual("<h1>spa</h1>", await client.GetStringAsync("/app/some/deep/route", Token));

        HttpResponseMessage legacy = await client.GetAsync("/legacy/a?b=1", Token);
        Assert.AreEqual(HttpStatusCode.MovedPermanently, legacy.StatusCode);
        Assert.AreEqual($"http://127.0.0.1:{port}/modern/a?b=1", legacy.Headers.Location!.ToString());

        Assert.AreEqual("modern:/modern/x:from=r&q=2", await client.GetStringAsync("/r/x?q=2", Token));
        Assert.AreEqual("user=bob id=42", await client.GetStringAsync("/u/bob/42", Token));

        HttpResponseMessage notFound = await client.GetAsync("/nothing", Token);
        Assert.AreEqual(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.AreEqual("custom not found", await notFound.Content.ReadAsStringAsync(Token));

        Assert.AreEqual(HttpStatusCode.Gone, (await client.GetAsync("/gone", Token)).StatusCode);
        HttpResponseMessage teapot = await client.GetAsync("/teapot", Token);
        Assert.AreEqual(HttpStatusCode.OK, teapot.StatusCode);
        Assert.AreEqual("custom not found", await teapot.Content.ReadAsStringAsync(Token));

        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/internal-only/x", Token)).StatusCode);
        Assert.AreEqual("x is one", await client.GetStringAsync("/if?x=1", Token));
        Assert.AreEqual("x is not one", await client.GetStringAsync("/if?x=2", Token));

        using var gold = new HttpRequestMessage(HttpMethod.Get, "/mapped");
        gold.Headers.Add("X-Tier", "GOLD");
        Assert.AreEqual("premium", await (await client.SendAsync(gold, Token)).Content.ReadAsStringAsync(Token));
        using var plat = new HttpRequestMessage(HttpMethod.Get, "/mapped");
        plat.Headers.Add("X-Tier", "platinum-plus");
        Assert.AreEqual("platinum", await (await client.SendAsync(plat, Token)).Content.ReadAsStringAsync(Token));
        Assert.AreEqual("standard", await client.GetStringAsync("/mapped", Token));
    }

    [TestMethod]
    public async Task HeadersGzipAccessControlAndBodyLimits()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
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
            _ = d.Write("conf/mime.types", "types { text/html html; text/css css; text/plain txt; }");
        });
        using HttpClient client = RunningServer.Client(port);

        using var gzRequest = new HttpRequestMessage(HttpMethod.Get, "/style.css");
        gzRequest.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        HttpResponseMessage gz = await client.SendAsync(gzRequest, Token);
        Assert.AreEqual("gzip", Assert.ContainsSingle(gz.Content.Headers.ContentEncoding));
        Assert.Contains("Accept-Encoding", gz.Headers.Vary);
        Assert.AreEqual("DENY", gz.Headers.GetValues("X-Frame-Options").Single());
        Assert.AreEqual(TimeSpan.FromHours(1), gz.Headers.CacheControl!.MaxAge);
        await using (var unzip = new GZipStream(await gz.Content.ReadAsStreamAsync(Token), CompressionMode.Decompress))
        using (var reader = new StreamReader(unzip))
        {
            Assert.AreEqual(new string('a', 4096), await reader.ReadToEndAsync(Token));
        }

        HttpResponseMessage plain = await client.GetAsync("/style.css", Token);
        Assert.IsEmpty(plain.Content.Headers.ContentEncoding);
        Assert.AreEqual(4096, plain.Content.Headers.ContentLength);

        HttpResponseMessage api = await client.GetAsync("/api/x", Token);
        Assert.IsTrue(api.Headers.Contains("X-Api"));
        Assert.IsFalse(api.Headers.Contains("X-Frame-Options"));

        HttpResponseMessage unauthorized = await client.GetAsync("/secret/data.txt", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.AreEqual("Basic realm=\"Restricted\"", unauthorized.Headers.WwwAuthenticate.ToString());
        using var authed = new HttpRequestMessage(HttpMethod.Get, "/secret/data.txt");
        authed.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:wonderland")));
        Assert.AreEqual("classified", await (await client.SendAsync(authed, Token)).Content.ReadAsStringAsync(Token));

        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("/blocked/x", Token)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("/lan/x", Token)).StatusCode);
        Assert.AreEqual("local ok", await client.GetStringAsync("/local/x", Token));

        HttpResponseMessage tooLarge = await client.PostAsync("/upload", new StringContent(new string('x', 100)), Token);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.AreEqual("uploaded", await (await client.PostAsync("/upload", new StringContent("tiny"), Token)).Content.ReadAsStringAsync(Token));
    }

    [TestMethod]
    public async Task SubFilterAndSafeSsiEchoTransformHtmlOverHttp()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                include mime.types;
                access_log off;
                server {
                    listen 127.0.0.1:{{port}};
                    root html;
                    sub_filter "Hello" "Hi $arg_name";
                    ssi on;
                    location /all/ { sub_filter_once off; }
                }
            }
            """, d =>
        {
            _ = d.Write("conf/mime.types", "types { text/html html; }");
            _ = d.Write("html/once.html", "Hello Hello <!--# echo var=\"http_x_echo\" encoding=\"entity\" default=\"missing\" --><!--# include virtual=\"/secret\" --><!--# execute cmd=\"whoami\" -->");
            _ = d.Write("html/all.html", "Hello Hello <!--# echo var=\"http_x_echo\" encoding=\"entity\" default=\"missing\" --><!--# echo var=\"not_a_safe_variable\" default=\"fallback\" encoding=\"none\" -->");
        });
        using HttpClient client = RunningServer.Client(port);
        client.DefaultRequestHeaders.Add("X-Echo", "<x>");

        HttpResponseMessage once = await client.GetAsync("/once.html?name=there", Token);
        Assert.AreEqual(HttpStatusCode.OK, once.StatusCode);
        Assert.AreEqual("Hi there Hello &lt;x&gt;", await once.Content.ReadAsStringAsync(Token));

        Assert.AreEqual("Hi there Hello &lt;x&gt;fallback", await client.GetStringAsync("/all.html?name=there", Token));
    }

    [TestMethod]
    public async Task ProxiesToUpstreamsWithUriReplacementFailoverAndRedirectRewriting()
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        int dead = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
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
        using HttpClient client = RunningServer.Client(front);

        HttpResponseMessage first = await client.GetAsync("/api/items/7?sort=asc", Token);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual("uri=/v1/items/7?sort=asc host=backend xri=127.0.0.1 xff=127.0.0.1 conn=close", await first.Content.ReadAsStringAsync(Token));

        HttpResponseMessage second = await client.GetAsync("/api/x", Token);
        Assert.AreEqual("200", second.Headers.GetValues("X-Upstream-Status").Single());

        Assert.AreEqual("uri=/raw/a%20b?c=1 host=127.0.0.1 xri= xff= conn=close", await client.GetStringAsync("/raw/a%20b?c=1", Token));

        HttpResponseMessage redirect = await client.GetAsync("/api/redirect", Token);
        Assert.AreEqual(HttpStatusCode.Found, redirect.StatusCode);
        Assert.AreEqual("/api/target", redirect.Headers.Location!.ToString());

        HttpResponseMessage body = await client.PostAsync("/api/echo-body", new StringContent("12345"), Token);
        Assert.AreEqual("len=5", await body.Content.ReadAsStringAsync(Token));

        HttpResponseMessage down = await client.GetAsync("/down/x", Token);
        Assert.AreEqual(HttpStatusCode.BadGateway, down.StatusCode);
    }

    [TestMethod]
    public async Task ProxiesWebSockets()
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{back}");
        await using WebApplication echo = builder.Build();
        _ = echo.UseWebSockets();
        echo.Run(async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
            byte[] buffer = new byte[1024];
            while (true)
            {
                WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }

                await ws.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, CancellationToken.None);
            }
        });
        await echo.StartAsync(Token);

        await using RunningServer server = await RunningServer.StartAsync($$"""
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
        byte[] buffer = new byte[64];
        WebSocketReceiveResult received = await ws.ReceiveAsync(buffer, Token);
        Assert.AreEqual("ping", Encoding.UTF8.GetString(buffer, 0, received.Count));
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Token);
        await echo.StopAsync(Token);
    }

    [TestMethod]
    public async Task ReloadAppliesNewConfigAndKeepsOldOneOnError()
    {
        int port = TestConfig.FreePort();
        string config = $$"""
            events {}
            http { access_log off; server { listen 127.0.0.1:{{port}}; location / { return 200 "v1"; } } }
            """;
        await using RunningServer server = await RunningServer.StartAsync(config);
        using HttpClient client = RunningServer.Client(port);
        Assert.AreEqual("v1", await client.GetStringAsync("/", Token));

        _ = server.Dir.Write("conf/nginx.conf", config.Replace("\"v1\"", "\"v2\"", StringComparison.Ordinal));
        Assert.IsNull(await server.Host.ReloadAsync());
        Assert.AreEqual("v2", await client.GetStringAsync("/", Token));

        _ = server.Dir.Write("conf/nginx.conf", "events {} http { bogus_directive; }");
        string? error = await server.Host.ReloadAsync();
        Assert.IsNotNull(error);
        Assert.Contains("unknown directive \"bogus_directive\"", error, StringComparison.Ordinal);
        Assert.AreEqual("v2", await client.GetStringAsync("/", Token));

        int newPort = TestConfig.FreePort();
        _ = server.Dir.Write("conf/nginx.conf", config.Replace(port.ToString(System.Globalization.CultureInfo.InvariantCulture), newPort.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        Assert.IsNull(await server.Host.ReloadAsync());
        using HttpClient newClient = RunningServer.Client(newPort);
        Assert.AreEqual("v1", await newClient.GetStringAsync("/", Token));
    }

    [TestMethod]
    public async Task WritesAccessLogInConfiguredFormat()
    {
        int port = TestConfig.FreePort();
        string logPath;
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                log_format compact '$request_method $uri $status "$http_user_agent" $arg_q';
                server {
                    listen 127.0.0.1:{{port}};
                    access_log logs/compact.log compact;
                    location / { return 204; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(port);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("tester/1.0");
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.GetAsync("/hello?q=42", Token)).StatusCode);
        logPath = Path.Combine(server.Prefix, "logs", "compact.log");
        await server.Host.StopAsync(graceful: true);
        await server.Host.Current.AccessLogs.DisposeAsync();
        Assert.AreEqual("GET /hello 204 \"tester/1.0\" 42", (await File.ReadAllLinesAsync(logPath, Token)).Single());
    }
}
