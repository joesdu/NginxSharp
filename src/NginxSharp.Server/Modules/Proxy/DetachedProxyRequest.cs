using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules.Proxy;

/// <summary>
/// Replays a cacheable GET through <see cref="ProxyHandler"/> without the client connection: the request is snapshotted
/// when created, so it can run after the client response finished (background update), and the upstream response is
/// buffered so the cache can still decide between it and a stale entry (revalidation, <c>proxy_cache_use_stale</c>).
/// </summary>
internal sealed class DetachedProxyRequest : IAsyncDisposable
{
    private const long BufferLimit = 1L << 30;

    private DetachedProxyRequest(RequestContext context, FileBufferingWriteStream body)
    {
        Context = context;
        Body = body;
    }

    public RequestContext Context { get; }

    public FileBufferingWriteStream Body { get; }

    public int StatusCode => Context.Http.Response.StatusCode;

    public static DetachedProxyRequest Create(RequestContext source, ProxySettings proxy, IEnumerable<KeyValuePair<string, string>> extraHeaders)
    {
        var http = new DefaultHttpContext();
        HttpRequest from = source.Request;
        HttpRequest to = http.Request;
        to.Method = from.Method;
        to.Scheme = from.Scheme;
        to.Host = from.Host;
        to.PathBase = from.PathBase;
        to.Path = from.Path;
        to.QueryString = from.QueryString;
        to.Protocol = from.Protocol;
        foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> header in from.Headers)
        {
            to.Headers[header.Key] = header.Value;
        }

        foreach ((string name, string value) in extraHeaders)
        {
            to.Headers[name] = value;
        }

        http.Features.Get<IHttpRequestFeature>()!.RawTarget = source.RequestUri;
        http.Connection.RemoteIpAddress = source.Http.Connection.RemoteIpAddress;
        http.Connection.RemotePort = source.Http.Connection.RemotePort;
        http.Connection.LocalIpAddress = source.Http.Connection.LocalIpAddress;
        http.Connection.LocalPort = source.Http.Connection.LocalPort;
        if (source.Http.Features.Get<ITlsConnectionFeature>() is { } tls)
        {
            http.Features.Set(tls);
        }

        if (source.Http.Features.Get<ITlsHandshakeFeature>() is { } handshake)
        {
            http.Features.Set(handshake);
        }

        var body = new FileBufferingWriteStream(64 * 1024, BufferLimit, proxy.GetTempDirectory);
        http.Response.Body = body;
        var context = new RequestContext(http, source.Config);
        context.CopyStateFrom(source);
        return new DetachedProxyRequest(context, body);
    }

    public Task<PhaseResult> ExecuteAsync(ProxySettings proxy, CancellationToken token)
    {
        Context.Http.RequestAborted = token;
        return ProxyHandler.HandleAsync(Context, proxy);
    }

    public ValueTask DisposeAsync() => Body.DisposeAsync();
}
