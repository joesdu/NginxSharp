using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class GrpcRetryTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task RetriesOnlyCallsTheServerCannotHaveProcessed()
    {
        int healthy = TestConfig.FreePort();
        int failing = TestConfig.FreePort();
        int closed = TestConfig.FreePort();
        int front = TestConfig.FreePort();
        int failures = 0;
        await using WebApplication good = await StartAsync(healthy, async context =>
        {
            string body = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
            context.Response.ContentType = "application/grpc";
            await context.Response.WriteAsync("good|" + body, context.RequestAborted);
        });
        await using WebApplication bad = await StartAsync(failing, async context =>
        {
            _ = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
            _ = Interlocked.Increment(ref failures);
            context.Response.StatusCode = 500;
        });

        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                upstream refused { server 127.0.0.1:{{closed}}; server 127.0.0.1:{{healthy}} backup; }
                upstream failing { server 127.0.0.1:{{failing}} max_fails=0; server 127.0.0.1:{{healthy}} backup; }
                server {
                    listen 127.0.0.1:{{front}};
                    http2 on;
                    add_header X-Status $upstream_status always;
                    location /refused/ { grpc_pass grpc://refused; }
                    location /safe/ { grpc_pass grpc://failing; grpc_next_upstream error timeout http_500; }
                    location /replay/ { grpc_pass grpc://failing; grpc_next_upstream error http_500 non_idempotent; grpc_next_upstream_tries 2; }
                }
            }
            """);

        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };

        // The first server refuses the connection: the call never reached it, so it moves on.
        (HttpStatusCode status, string body, string upstream) = await CallAsync(client, front, "/refused/Svc/Call", "one");
        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.AreEqual("good|one", body);
        Assert.AreEqual("502, 200", upstream);

        // A 500 came from a server that processed the call; without non_idempotent it is not repeated.
        (status, _, upstream) = await CallAsync(client, front, "/safe/Svc/Call", "two");
        Assert.AreEqual(HttpStatusCode.InternalServerError, status);
        Assert.AreEqual("500", upstream);

        // With non_idempotent the call, including its body, is sent to the next server.
        (status, body, upstream) = await CallAsync(client, front, "/replay/Svc/Call", "three");
        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.AreEqual("good|three", body);
        Assert.AreEqual("500, 200", upstream);
        Assert.AreEqual(2, failures);
    }

    private async Task<(HttpStatusCode, string, string)> CallAsync(HttpClient client, int port, string path, string payload)
    {
        using var content = new StringContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{port}{path}", content, Token);
        string upstream = response.Headers.TryGetValues("X-Status", out IEnumerable<string>? values) ? values.Single() : "";
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Token), upstream);
    }

    private async Task<WebApplication> StartAsync(int port, RequestDelegate handler)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http2));
        WebApplication app = builder.Build();
        app.Run(handler);
        await app.StartAsync(Token);
        return app;
    }
}
