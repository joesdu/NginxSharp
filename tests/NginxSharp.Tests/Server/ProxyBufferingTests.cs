using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class ProxyBufferingTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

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
                location /stall { proxy_read_timeout 300ms; proxy_pass http://127.0.0.1:{{back}}; }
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
    }
}
