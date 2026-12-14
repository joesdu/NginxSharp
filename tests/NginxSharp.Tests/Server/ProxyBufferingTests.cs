using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class ProxyBufferingTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task CompilesProxyBufferSettings()
    {
        using var dir = new TempDir();
        string tempPath = Path.Combine(dir.Path, "proxy-temp");
        await using RuntimeConfig config = TestConfig.Compile("""
            events {} http { proxy_buffers 2 16k; proxy_buffer_size 4k; proxy_max_temp_file_size 2m; proxy_temp_path proxy-temp;
                server { listen 127.0.0.1:8080;
                    location / { proxy_pass http://127.0.0.1:8081; }
                    location /small { proxy_buffer_size 1k; proxy_pass http://127.0.0.1:8081; }
                    location /large { proxy_buffers 16 1m; proxy_pass http://127.0.0.1:8081; }
                }
            }
            """, dir);
        ProxySettings Proxy(string path) => config.Http!.Servers[0].Locations.Find(path).Location!.Proxy!;
        Assert.AreEqual(32 * 1024, Proxy("/").BufferSize);
        Assert.AreEqual(1024, Proxy("/small").BufferSize);
        Assert.AreEqual(64 * 1024, Proxy("/large").BufferSize);
        Assert.AreEqual(1024 * 1024, Proxy("/").MaxTempFileSize);
        Assert.AreEqual(tempPath, Proxy("/").TempPath);
        Assert.IsFalse(Directory.Exists(tempPath));
    }

    [TestMethod]
    [DataRow("proxy_buffer_size 0;")]
    [DataRow("proxy_buffers 1 16k;")]
    [DataRow("proxy_buffers 2 0;")]
    [DataRow("proxy_buffers 2 9223372036854775807;")]
    [DataRow("proxy_max_temp_file_size -1;")]
    [DataRow("proxy_max_temp_file_size 17179869184g;")]
    [DataRow("proxy_temp_path $uri;")]
    [DataRow("proxy_temp_path spills 1 2;")]
    public void RejectsInvalidProxyBufferSettings(string directive)
    {
        using var dir = new TempDir();
        _ = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile($$"""
            events {} http { server { listen 8080; location / {
                {{directive}} proxy_pass http://127.0.0.1:8081;
            } } }
            """, dir));
    }

    [TestMethod]
    [DataRow("0", 1024, false)]
    [DataRow("4k", 4096, true)]
    public async Task FlushesBoundedPrefixBeforeUpstreamFinishes(string maxFile, int prefix, bool spills)
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{back}");
        await using WebApplication app = builder.Build();
        byte[] data = new byte[prefix + 137];
        Random.Shared.NextBytes(data);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Run(async ctx =>
        {
            await ctx.Response.Body.WriteAsync(data.AsMemory(0, prefix), ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            await resume.Task.WaitAsync(ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(data.AsMemory(prefix), ctx.RequestAborted);
        });
        await app.StartAsync(Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { proxy_temp_path spills; server { listen 127.0.0.1:{{front}};
                proxy_buffer_size 1k;
                location / { proxy_max_temp_file_size {{maxFile}}; proxy_pass http://127.0.0.1:{{back}}; }
            } }
            """);
        using HttpClient client = RunningServer.Client(front);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] received = new byte[data.Length];
        try
        {
            using HttpResponseMessage response = await client.GetAsync("/", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Stream stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            await stream.ReadExactlyAsync(received.AsMemory(0, prefix), deadline.Token);
            _ = resume.TrySetResult();
            await stream.ReadExactlyAsync(received.AsMemory(prefix), deadline.Token);
            CollectionAssert.AreEqual(data, received);
        }
        finally
        {
            _ = resume.TrySetResult();
        }

        string path = Path.Combine(server.Prefix, "spills");
        Assert.AreEqual(spills, Directory.Exists(path));
        if (spills)
        {
            Assert.IsEmpty(Directory.GetFiles(path));
        }
    }

    [TestMethod]
    [DataRow("on", false, false)]
    [DataRow("off", false, true)]
    [DataRow("on", true, true)]
    public async Task ProxyResponseBuffering(string mode, bool events, bool streams)
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{back}");
        await using WebApplication app = builder.Build();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Run(async ctx =>
        {
            ctx.Response.ContentType = events ? "text/event-stream" : "text/plain";
            await ctx.Response.WriteAsync("first", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            sent.SetResult();
            await resume.Task.WaitAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsync("last", ctx.RequestAborted);
        });
        await app.StartAsync(Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { proxy_buffering {{mode}}; server { listen 127.0.0.1:{{front}};
                location / { proxy_pass http://127.0.0.1:{{back}}; }
            } }
            """);
        using HttpClient client = RunningServer.Client(front);
        Task<HttpResponseMessage> pending = client.GetAsync("/", HttpCompletionOption.ResponseHeadersRead, Token);
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            if (streams)
            {
                byte[] first = new byte[5];
                HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), Token);
                Stream stream = await response.Content.ReadAsStreamAsync(Token);
                await stream.ReadExactlyAsync(first, Token);
                CollectionAssert.AreEqual("first"u8.ToArray(), first);
            }
            else
            {
                await Task.Delay(150, Token);
                Assert.IsFalse(pending.IsCompleted);
            }
        }
        finally
        {
            _ = resume.TrySetResult();
        }

        using HttpResponseMessage result = await pending;
        using var reader = new StreamReader(await result.Content.ReadAsStreamAsync(Token));
        Assert.AreEqual(streams ? "last" : "firstlast", await reader.ReadToEndAsync(Token));
    }

    [TestMethod]
    [DataRow("on", "1.1", false)]
    [DataRow("off", "1.1", true)]
    [DataRow("off", "1.0", false)]
    public async Task ProxyChunkedUpload(string mode, string version, bool streams)
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{back}");
        await using WebApplication app = builder.Build();
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Run(async ctx =>
        {
            byte[] data = new byte[6];
            await ctx.Request.Body.ReadExactlyAsync(data.AsMemory(0, 3), ctx.RequestAborted);
            _ = seen.TrySetResult();
            await ctx.Request.Body.ReadExactlyAsync(data.AsMemory(3), ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(data, ctx.RequestAborted);
        });
        await app.StartAsync(Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server { listen 127.0.0.1:{{front}};
                location / { proxy_pass http://127.0.0.1:{{back}}; proxy_http_version {{version}}; proxy_request_buffering {{mode}}; }
            } }
            """);
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, front, Token);
        NetworkStream socket = client.GetStream();
        await socket.WriteAsync("POST / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n"u8.ToArray(), Token);
        if (streams)
        {
            await seen.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        }
        else
        {
            await Task.Delay(150, Token);
            Assert.IsFalse(seen.Task.IsCompleted);
        }

        await socket.WriteAsync("3\r\ndef\r\n0\r\n\r\n"u8.ToArray(), Token);
        using var reader = new StreamReader(socket);
        Assert.Contains("abcdef", await reader.ReadToEndAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ProxySpillAndTimeoutBeforeCommit()
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{back}");
        await using WebApplication app = builder.Build();
        app.Run(async ctx =>
        {
            if (ctx.Request.Path == "/stall")
            {
                await ctx.Response.WriteAsync("partial", ctx.RequestAborted);
                await Task.Delay(TimeSpan.FromSeconds(3), ctx.RequestAborted);
                return;
            }

            await ctx.Request.Body.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        });
        await app.StartAsync(Token);
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { client_max_body_size 3m; server { listen 127.0.0.1:{{front}};
                location / { proxy_pass http://127.0.0.1:{{back}}; }
                location /stall {
                    proxy_read_timeout 500ms; proxy_buffer_size 2; proxy_temp_path timeout-spill;
                    proxy_pass http://127.0.0.1:{{back}};
                }
            } }
            """);
        using HttpClient client = RunningServer.Client(front);
        byte[] bytes = new byte[1_100_123];
        Random.Shared.NextBytes(bytes);
        using var body = new ByteArrayContent(bytes);
        using HttpResponseMessage result = await client.PostAsync("/", body, Token);
        CollectionAssert.AreEqual(bytes, await result.Content.ReadAsByteArrayAsync(Token));
        using HttpResponseMessage stalled = await client.GetAsync("/stall", Token);
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, stalled.StatusCode);
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(server.Prefix, "timeout-spill")));
    }
}
