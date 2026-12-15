using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class GrpcTests(TestContext testContext)
{
    [TestMethod]
    public async Task ForwardsHttp2GrpcBodyHeadersAndTrailers()
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, back, listen => listen.Protocols = HttpProtocols.Http2));
        await using WebApplication upstream = builder.Build();
        upstream.MapPost("/{**path}", async context =>
        {
            using var body = new StreamReader(context.Request.Body);
            string requestBody = await body.ReadToEndAsync(context.RequestAborted);
            context.Response.ContentType = "application/grpc";
            context.Response.Headers["x-upstream-header"] = context.Request.Headers["x-request-id"].ToString();
            context.Response.DeclareTrailer("grpc-status");
            await context.Response.WriteAsync($"{context.Request.Path}|{requestBody}", context.RequestAborted);
            context.Response.AppendTrailer("grpc-status", "0");
        });
        await upstream.StartAsync(testContext.CancellationToken);

        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server { listen 127.0.0.1:{{front}}; http2 on;
                location / { grpc_set_header x-request-id configured; grpc_pass grpc://127.0.0.1:{{back}}; }
            } }
            """);

        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var content = new ByteArrayContent("payload"u8.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{front}/helloworld.Greeter/SayHello", content, testContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(HttpVersion.Version20, response.Version);
        Assert.AreEqual("configured", response.Headers.GetValues("x-upstream-header").Single());
        Assert.AreEqual("/helloworld.Greeter/SayHello|payload", await response.Content.ReadAsStringAsync(testContext.CancellationToken));
        Assert.AreEqual("0", response.TrailingHeaders.GetValues("grpc-status").Single());
    }
}
