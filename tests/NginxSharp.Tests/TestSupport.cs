using System.Net;
using System.Net.Sockets;
using NginxSharp.Server.Compilation;
using NginxSharp.Server.Hosting;
using NginxSharp.Server.Model;

namespace NginxSharp.Tests;

/// <summary>A temporary directory used as an nginx prefix.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nginxsharp-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Write(string relative, string content)
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class TestConfig
{
    /// <summary>Compiles configuration text (written to <c>conf/nginx.conf</c> under a temp prefix) without opening logs.</summary>
    public static RuntimeConfig Compile(string text, TempDir dir)
    {
        dir.Write("conf/nginx.conf", text);
        return ConfigBootstrap.Load(new StartupOptions(dir.Path, "conf/nginx.conf"), openLogs: false);
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>Runs a real NginxSharp instance (Kestrel) for integration tests.</summary>
internal sealed class RunningServer : IAsyncDisposable
{
    private readonly TempDir _dir;

    private RunningServer(TempDir dir, NginxHost host, StartupOptions options)
    {
        _dir = dir;
        Host = host;
        Options = options;
    }

    public NginxHost Host { get; }

    public StartupOptions Options { get; }

    public string Prefix => _dir.Path;

    public TempDir Dir => _dir;

    public static async Task<RunningServer> StartAsync(string config, Action<TempDir>? files = null)
    {
        var dir = new TempDir();
        files?.Invoke(dir);
        dir.Write("conf/nginx.conf", config);
        var options = new StartupOptions(dir.Path, "conf/nginx.conf");
        var runtime = ConfigBootstrap.Load(options, openLogs: true);
        runtime.ErrorLog = NginxHost.CreateErrorLog(runtime);
        var host = new NginxHost(() => ConfigBootstrap.Load(options, openLogs: true));
        await host.StartAsync(runtime);
        return new RunningServer(dir, host, options);
    }

    public static HttpClient Client(int port) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
    })
    {
        BaseAddress = new Uri($"http://127.0.0.1:{port}"),
        Timeout = TimeSpan.FromSeconds(30),
    };

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(graceful: false);
        await Host.DisposeAsync();
        _dir.Dispose();
    }
}
