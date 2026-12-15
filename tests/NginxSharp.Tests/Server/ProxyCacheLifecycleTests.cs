using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NginxSharp.Server.Modules.Proxy;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class ProxyCacheLifecycleTests(TestContext testContext)
{
    private CancellationToken Token => testContext.CancellationToken;

    [TestMethod]
    public async Task DiskEntriesSurviveRestartAndCorruptFilesAreDropped()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "cache");
        var zone = new ProxyCacheZone(1024 * 1024, 1024 * 1024, TimeSpan.FromMinutes(5), path, [1, 2]);
        KeyValuePair<string, StringValues>[] headers = [new("Content-Type", "text/plain"), new("ETag", "\"v1\"")];
        var entry = new CachedResponse(headers, DateTime.UtcNow, TimeSpan.FromMinutes(1), ProxyCacheZone.EntrySize(5, headers))
        {
            BodyLength = 5,
            StaleIfError = TimeSpan.FromSeconds(30),
        };
        byte[] header = ProxyCacheZone.EncodeHeader("key", entry);
        string temp;
        await using (FileStream file = zone.CreateTempFile())
        {
            temp = file.Name;
            await file.WriteAsync(header, Token);
            await file.WriteAsync("hello"u8.ToArray(), Token);
        }

        zone.Store("key", entry with { File = temp, BodyOffset = header.Length });
        Assert.IsFalse(File.Exists(temp));
        string stored = zone.Lookup("key")!.File!;
        Assert.AreEqual(path, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(stored))));
        File.WriteAllText(Path.Combine(path, "junk"), "not a cache file");
        _ = Directory.CreateDirectory(Path.Combine(path, "temp"));
        File.WriteAllText(Path.Combine(path, "temp", "partial"), "x");

        var restarted = new ProxyCacheZone(1024 * 1024, 1024 * 1024, TimeSpan.FromMinutes(5), path, [1, 2]);
        await restarted.WaitLoadedAsync();
        CachedResponse loaded = restarted.Lookup("key")!;
        Assert.AreEqual(stored, loaded.File);
        Assert.AreEqual("\"v1\"", loaded.Header("ETag"));
        Assert.AreEqual(TimeSpan.FromSeconds(30), loaded.StaleIfError);
        using (var reader = new FileStream(loaded.File!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            reader.Position = loaded.BodyOffset;
            byte[] body = new byte[loaded.BodyLength];
            await reader.ReadExactlyAsync(body, Token);
            Assert.AreEqual("hello", System.Text.Encoding.ASCII.GetString(body));
        }

        Assert.IsFalse(File.Exists(Path.Combine(path, "junk")));
        Assert.IsFalse(File.Exists(Path.Combine(path, "temp", "partial")));
    }

    [TestMethod]
    public async Task CacheSurvivesReloadUntilThePolicyChanges()
    {
        int front = TestConfig.FreePort();
        int back = TestConfig.FreePort();
        string config = $$"""
            events {}
            http {
                access_log off;
                proxy_cache_path cache levels=1:2 keys_zone=z:1m;
                server {
                    listen 127.0.0.1:{{front}};
                    proxy_cache z;
                    proxy_cache_valid 200 1m;
                    add_header X-Cache $upstream_cache_status;
                    location / { proxy_pass http://127.0.0.1:{{back}}; }
                }
                server { listen 127.0.0.1:{{back}}; location / { return 200 $request_id; } }
            }
            """;
        await using RunningServer server = await RunningServer.StartAsync(config);
        using HttpClient client = RunningServer.Client(front);
        (string status, string body) = await GetAsync(client, "/a");
        Assert.AreEqual("MISS", status);
        Assert.AreEqual(("HIT", body), await GetAsync(client, "/a"));
        Assert.IsTrue(Directory.EnumerateFiles(Path.Combine(server.Prefix, "cache"), "*", SearchOption.AllDirectories).Any());

        Assert.IsNull(await server.Host.ReloadAsync());
        Assert.AreEqual(("HIT", body), await GetAsync(client, "/a"));

        _ = server.Dir.Write("conf/nginx.conf", config.Replace("proxy_cache_valid 200 1m;", "proxy_cache_valid 200 1m; proxy_set_header X-Policy 2;", StringComparison.Ordinal));
        Assert.IsNull(await server.Host.ReloadAsync());
        Assert.AreEqual("MISS", (await GetAsync(client, "/a")).Status);
    }

    [TestMethod]
    public async Task RevalidatesExpiredEntriesAndServesStaleOnConfiguredErrors()
    {
        await using var backend = await Backend.StartAsync(Token);
        int front = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                proxy_cache_path cache keys_zone=z:1m;
                server {
                    listen 127.0.0.1:{{front}};
                    proxy_cache z;
                    proxy_cache_valid 200 300ms;
                    proxy_cache_revalidate on;
                    proxy_cache_use_stale error timeout http_503;
                    add_header X-Cache $upstream_cache_status;
                    location / { proxy_pass http://127.0.0.1:{{backend.Port}}; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(front);
        Assert.AreEqual(("MISS", "body1"), await GetAsync(client, "/r"));
        Assert.AreEqual(("HIT", "body1"), await GetAsync(client, "/r"));

        await Task.Delay(400, Token);
        Assert.AreEqual(("REVALIDATED", "body1"), await GetAsync(client, "/r"));
        Assert.AreEqual("\"v1\"", backend.LastIfNoneMatch);
        Assert.AreEqual(("HIT", "body1"), await GetAsync(client, "/r"));

        await Task.Delay(400, Token);
        backend.Fail = true;
        Assert.AreEqual(("STALE", "body1"), await GetAsync(client, "/r"));

        backend.Fail = false;
        backend.Version = 2;
        Assert.AreEqual(("EXPIRED", "body2"), await GetAsync(client, "/r"));
        Assert.AreEqual(("HIT", "body2"), await GetAsync(client, "/r"));
    }

    [TestMethod]
    public async Task BackgroundUpdateServesStaleWhileRefreshing()
    {
        await using var backend = await Backend.StartAsync(Token);
        int front = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                proxy_cache_path cache keys_zone=z:1m;
                server {
                    listen 127.0.0.1:{{front}};
                    proxy_cache z;
                    proxy_cache_valid 200 300ms;
                    proxy_cache_use_stale updating;
                    proxy_cache_background_update on;
                    add_header X-Cache $upstream_cache_status;
                    location / { proxy_pass http://127.0.0.1:{{backend.Port}}; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(front);
        Assert.AreEqual(("MISS", "body1"), await GetAsync(client, "/b"));
        await Task.Delay(400, Token);
        backend.Version = 2;
        Assert.AreEqual(("UPDATING", "body1"), await GetAsync(client, "/b"));
        await WaitForAsync(client, "/b", ("HIT", "body2"));
    }

    [TestMethod]
    public async Task HonorsStaleCacheControlExtensionsAndMustRevalidate()
    {
        await using var backend = await Backend.StartAsync(Token);
        int front = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                proxy_cache_path cache keys_zone=z:1m;
                server {
                    listen 127.0.0.1:{{front}};
                    proxy_cache z;
                    proxy_cache_valid 200 1m;
                    proxy_cache_background_update on;
                    proxy_cache_use_stale http_503;
                    add_header X-Cache $upstream_cache_status;
                    location / { proxy_pass http://127.0.0.1:{{backend.Port}}; }
                }
            }
            """);
        using HttpClient client = RunningServer.Client(front);
        Assert.AreEqual(("MISS", "body1"), await GetAsync(client, "/swr"));
        Assert.AreEqual(("MISS", "body1"), await GetAsync(client, "/sie"));
        Assert.AreEqual(("MISS", "body1"), await GetAsync(client, "/must"));
        Assert.AreEqual(("HIT", "body1"), await GetAsync(client, "/swr"));

        await Task.Delay(2200, Token);
        backend.Version = 2;
        Assert.AreEqual(("UPDATING", "body1"), await GetAsync(client, "/swr"));
        await WaitForAsync(client, "/swr", ("HIT", "body2"));

        backend.Fail = true;
        Assert.AreEqual(("STALE", "body1"), await GetAsync(client, "/sie"));
        using HttpResponseMessage must = await client.GetAsync("/must", Token);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, must.StatusCode);
    }

    private async Task WaitForAsync(HttpClient client, string path, (string, string) expected)
    {
        for (int i = 0; i < 100; i++)
        {
            if (await GetAsync(client, path) == expected)
            {
                return;
            }

            await Task.Delay(50, Token);
        }

        Assert.Fail($"{path} never returned {expected}");
    }

    private async Task<(string Status, string Body)> GetAsync(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(path, Token);
        string body = await response.Content.ReadAsStringAsync(Token);
        return (response.Headers.TryGetValues("X-Cache", out IEnumerable<string>? values) ? values.Single() : "", body);
    }

    /// <summary>An origin with a validator, switchable failures and per-path Cache-Control.</summary>
    private sealed class Backend : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Backend(WebApplication app, int port)
        {
            _app = app;
            Port = port;
        }

        public int Port { get; }

        public volatile int Version = 1;

        public volatile bool Fail;

        public string? LastIfNoneMatch { get; private set; }

        public static async Task<Backend> StartAsync(CancellationToken token)
        {
            int port = TestConfig.FreePort();
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            _ = builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            WebApplication app = builder.Build();
            var backend = new Backend(app, port);
            app.Run(async http =>
            {
                string etag = $"\"v{backend.Version}\"";
                backend.LastIfNoneMatch = http.Request.Headers.IfNoneMatch.ToString();
                if (backend.Fail)
                {
                    http.Response.StatusCode = 503;
                    return;
                }

                http.Response.Headers.ETag = etag;
                http.Response.Headers.CacheControl = http.Request.Path.Value switch
                {
                    "/swr" => "max-age=2, stale-while-revalidate=30",
                    "/sie" => "max-age=2, stale-if-error=30",
                    "/must" => "max-age=2, must-revalidate",
                    _ => StringValues.Empty,
                };
                if (backend.LastIfNoneMatch == etag)
                {
                    http.Response.StatusCode = 304;
                    return;
                }

                string body = $"body{backend.Version}";
                http.Response.ContentLength = body.Length;
                await http.Response.WriteAsync(body, http.RequestAborted);
            });
            await app.StartAsync(token);
            return backend;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }
}
