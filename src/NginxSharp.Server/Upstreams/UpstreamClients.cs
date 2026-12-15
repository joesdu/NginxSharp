using System.Collections.Concurrent;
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

    private static readonly ConcurrentDictionary<string, string> UnixHosts = new(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>
    /// A stable host name standing for a unix domain socket. Request URIs and connection pools key on it, and the
    /// connect callback maps it back to the socket path.
    /// </summary>
    internal static string UnixHost(string path)
    {
        string host = $"unix-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)), 0, 10)}.invalid";
        UnixHosts[host] = path;
        return host;
    }

    /// <summary>Opens a stream socket to a host and port, or to the unix socket a <see cref="UnixHost"/> name stands for.</summary>
    internal static async ValueTask<Socket> ConnectSocketAsync(string host, int port, CancellationToken token)
    {
        bool unix = UnixHosts.TryGetValue(host, out string? path);
        Socket socket = unix ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (unix)
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path!), token);
            }
            else
            {
                await socket.ConnectAsync(new DnsEndPoint(host, port), token);
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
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
        long started = Stopwatch.GetTimestamp();
        Socket socket;
        try
        {
            socket = await ConnectSocketAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"upstream timed out (110: Connection timed out) while connecting to upstream");
        }

        if (options.TryGetValue(ConnectedKey, out Action<TimeSpan>? connected))
        {
            connected(Stopwatch.GetElapsedTime(started));
        }

        return new NetworkStream(socket, ownsSocket: true);
    }
}
