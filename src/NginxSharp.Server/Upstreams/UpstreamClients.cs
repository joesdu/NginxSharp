using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace NginxSharp.Server.Upstreams;

/// <summary>Shared HTTP clients for talking to upstream servers (one connection pool per configuration generation).</summary>
public sealed class UpstreamClients : IDisposable
{
    public static readonly HttpRequestOptionsKey<TimeSpan> ConnectTimeoutKey = new("nginx.connect_timeout");
    public static readonly HttpRequestOptionsKey<Action<TimeSpan>> ConnectedKey = new("nginx.connected");

    private readonly Lazy<HttpMessageInvoker> _verifying = new(() => Create(verify: true));
    private readonly Lazy<HttpMessageInvoker> _nonVerifying = new(() => Create(verify: false));

    public HttpMessageInvoker Get(bool verifySsl) => verifySsl ? _verifying.Value : _nonVerifying.Value;

    public void Dispose()
    {
        if (_verifying.IsValueCreated)
        {
            _verifying.Value.Dispose();
        }

        if (_nonVerifying.IsValueCreated)
        {
            _nonVerifying.Value.Dispose();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5359", Justification = "nginx does not verify upstream certificates unless proxy_ssl_verify is on")]
    private static HttpMessageInvoker Create(bool verify)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = Timeout.InfiniteTimeSpan,
            ResponseDrainTimeout = TimeSpan.FromSeconds(2),
            MaxResponseHeadersLength = 64,
            EnableMultipleHttp2Connections = true,
            ActivityHeadersPropagator = null,
            ConnectCallback = ConnectAsync,
        };
        if (!verify)
        {
            handler.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true };
        }

        return new HttpMessageInvoker(handler, disposeHandler: true);
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        HttpRequestOptions options = context.InitialRequestMessage.Options;
        TimeSpan timeout = options.TryGetValue(ConnectTimeoutKey, out TimeSpan t) ? t : TimeSpan.FromSeconds(60);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        long started = Stopwatch.GetTimestamp();
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException($"upstream timed out (110: Connection timed out) while connecting to upstream");
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        if (options.TryGetValue(ConnectedKey, out Action<TimeSpan>? connected))
        {
            connected(Stopwatch.GetElapsedTime(started));
        }

        return new NetworkStream(socket, ownsSocket: true);
    }
}
