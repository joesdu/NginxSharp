using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules.Grpc;

/// <summary>Forwards gRPC requests over an HTTP/2 upstream and preserves response trailers.</summary>
public static class GrpcHandler
{
    private static readonly HashSet<string> HopByHop =
    [
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "Trailer",
    ];

    public static async Task<PhaseResult> HandleAsync(RequestContext ctx, GrpcSettings settings)
    {
        ProxyTarget? target = settings.StaticTarget;
        if (target is null)
        {
            (ProxyTarget? parsed, string? error) = ctx.Config.Upstreams.ParseGrpc(settings.Target.Evaluate(ctx));
            if (parsed is null)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, error ?? "invalid grpc_pass", ctx);
                return new Finish(StatusCodes.Status500InternalServerError);
            }

            target = parsed;
        }

        ctx.ProxyHost = target.ProxyHost;
        ctx.ProxyPort = target.ProxyPort;
        string path = BuildUpstreamUri(ctx, settings, target);
        var body = new ReplayableBody(ctx.Request.Body, settings.RetryBufferSize);
        HashSet<UpstreamPeer> tried = [];
        List<string> addrs = [];
        List<string> statuses = [];
        long started = Stopwatch.GetTimestamp();
        HttpRequestMessage? request = null;
        CancellationTokenSource? attempt = null;
        UpstreamPeer peer;
        HttpResponseMessage upstream;
        try
        {
            while (true)
            {
                if (target.Upstream.Select(ctx, tried) is not { } next)
                {
                    ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"no live upstreams while connecting to upstream, upstream: \"grpc://{target.Upstream.Name}{path}\"", ctx);
                    addrs.Add(target.Upstream.Name);
                    statuses.Add("502");
                    SetVariables(ctx, addrs, statuses);
                    return new Finish(StatusCodes.Status502BadGateway);
                }

                peer = next;
                _ = tried.Add(peer);
                addrs.Add(peer.Name);
                request?.Dispose();
                request = BuildRequest(ctx, settings, target, peer, path, body.Open());
                attempt?.Dispose();
                attempt = CancellationTokenSource.CreateLinkedTokenSource(ctx.Http.RequestAborted);
                attempt.CancelAfter(settings.ReadTimeout);
                try
                {
                    upstream = await ctx.Config.Clients.Get(target.Scheme == "https").SendAsync(request, attempt.Token);
                }
                catch (OperationCanceledException) when (ctx.Aborted)
                {
                    peer.Release(false);
                    ctx.Status = 499;
                    SetVariables(ctx, addrs, statuses);
                    return Handled.Instance;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
                {
                    peer.Release(true);
                    bool timeout = ex is OperationCanceledException || ex.GetBaseException() is TimeoutException;
                    statuses.Add(timeout ? "504" : "502");
                    ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"grpc upstream request failed ({ex.GetBaseException().Message}), upstream: \"grpc://{peer.Name}{path}\"", ctx);
                    if (CanRetry(ctx, settings, timeout ? NextUpstreamConditions.Timeout : NextUpstreamConditions.Error, Unprocessed(ex), body, tried.Count, started))
                    {
                        continue;
                    }

                    SetVariables(ctx, addrs, statuses);
                    return new Finish(timeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway);
                }

                int status = (int)upstream.StatusCode;
                statuses.Add(status.ToString(System.Globalization.CultureInfo.InvariantCulture));
                NextUpstreamConditions condition = status switch
                {
                    500 => NextUpstreamConditions.Http500,
                    502 => NextUpstreamConditions.Http502,
                    503 => NextUpstreamConditions.Http503,
                    504 => NextUpstreamConditions.Http504,
                    403 => NextUpstreamConditions.Http403,
                    404 => NextUpstreamConditions.Http404,
                    429 => NextUpstreamConditions.Http429,
                    _ => NextUpstreamConditions.Off,
                };
                if (condition != NextUpstreamConditions.Off && CanRetry(ctx, settings, condition, unprocessed: false, body, tried.Count, started))
                {
                    upstream.Dispose();
                    peer.Release(status is 500 or 502 or 503 or 504 or 429);
                    continue;
                }

                break;
            }

            SetVariables(ctx, addrs, statuses);
            return await SendResponseAsync(ctx, upstream, peer, attempt.Token);
        }
        finally
        {
            request?.Dispose();
            attempt?.Dispose();
        }
    }

    private static void SetVariables(RequestContext ctx, List<string> addrs, List<string> statuses)
    {
        ctx.UpstreamAddr = string.Join(", ", addrs);
        ctx.UpstreamStatus = string.Join(", ", statuses);
    }

    /// <summary>
    /// gRPC calls are POST requests, so a call that may have reached the server is repeated only with
    /// <c>non_idempotent</c>. A connection that was never established and a stream the server refused (HTTP/2
    /// REFUSED_STREAM, RFC 9113 section 8.7) did not reach it. The body must also still be replayable.
    /// </summary>
    private static bool CanRetry(RequestContext ctx, GrpcSettings settings, NextUpstreamConditions condition, bool unprocessed, ReplayableBody body, int tries, long started) =>
        settings.NextUpstream.HasFlag(condition) && !ctx.Aborted && body.Replayable &&
        (settings.NextUpstreamTries == 0 || tries < settings.NextUpstreamTries) &&
        (settings.NextUpstreamTimeout <= TimeSpan.Zero || Stopwatch.GetElapsedTime(started) < settings.NextUpstreamTimeout) &&
        (unprocessed || settings.NextUpstream.HasFlag(NextUpstreamConditions.NonIdempotent));

    private static bool Unprocessed(Exception ex)
    {
        for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
        {
            if (inner is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or HttpProtocolException { ErrorCode: 0x7 })
            {
                return true;
            }
        }

        return false;
    }

    private static HttpRequestMessage BuildRequest(RequestContext ctx, GrpcSettings settings, ProxyTarget target, UpstreamPeer peer, string path, Stream body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{target.Scheme}://{peer.Address}{path}"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Options.Set(UpstreamClients.ConnectTimeoutKey, settings.ConnectTimeout);
        request.Content = new NonDisposingStreamContent(body, ctx.Request.ContentLength);

        var overridden = new HashSet<string>(settings.SetHeaders.Select(h => h.Name), StringComparer.OrdinalIgnoreCase);
        foreach ((string? name, Microsoft.Extensions.Primitives.StringValues values) in ctx.Request.Headers)
        {
            if (name.StartsWith(':') || HopByHop.Contains(name) || overridden.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AddHeader(request, name, values.ToString());
        }

        foreach ((string? name, ComplexValue value) in settings.SetHeaders)
        {
            string evaluated = value.Evaluate(ctx);
            if (evaluated.Length == 0 || HopByHop.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Host = evaluated;
            }
            else
            {
                AddHeader(request, name, evaluated);
            }
        }

        return request;
    }

    private static async Task<PhaseResult> SendResponseAsync(RequestContext ctx, HttpResponseMessage upstream, UpstreamPeer peer, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            using (upstream)
            {
                ctx.UpstreamResponse = upstream;
                ctx.Status = ctx.Response.StatusCode = (int)upstream.StatusCode;
                CopyHeaders(ctx.Response, upstream.Headers);
                CopyHeaders(ctx.Response, upstream.Content.Headers);
                await using Stream source = await upstream.Content.ReadAsStreamAsync(cts.Token);
                await source.CopyToAsync(ctx.Response.Body, cts.Token);
                await ctx.Response.Body.FlushAsync(ctx.Http.RequestAborted);
                if (ctx.Response.SupportsTrailers())
                {
                    foreach ((string name, IEnumerable<string> values) in upstream.TrailingHeaders)
                    {
                        if (HopByHop.Contains(name))
                        {
                            continue;
                        }

                        foreach (string value in values)
                        {
                            ctx.Response.AppendTrailer(name, value);
                        }
                    }
                }
            }
        }
        finally
        {
            peer.Release(false);
        }

        return Handled.Instance;
    }

    private static void AddHeader(HttpRequestMessage request, string name, string value)
    {
        if (request.Headers.TryAddWithoutValidation(name, value))
        {
            return;
        }

        _ = request.Content!.Headers.TryAddWithoutValidation(name, value);
    }

    private static void CopyHeaders(HttpResponse response, HttpHeaders headers)
    {
        foreach ((string name, IEnumerable<string> values) in headers)
        {
            if (HopByHop.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            response.Headers.Append(name, values.ToArray());
        }
    }

    private static string BuildUpstreamUri(RequestContext ctx, GrpcSettings settings, ProxyTarget target)
    {
        string args = string.IsNullOrEmpty(ctx.Args) ? "" : "?" + ctx.Args;
        if (target.Uri is null)
        {
            return !ctx.IsInternal && ctx.UriChanges == 0 ? ctx.RequestUri : UriNormalizer.Escape(ctx.Uri) + args;
        }

        string rest = settings.LocationKind is LocationKind.Prefix or LocationKind.PrefixNoRegex && ctx.Uri.StartsWith(settings.LocationPrefix, StringComparison.OrdinalIgnoreCase)
            ? ctx.Uri[settings.LocationPrefix.Length..]
            : settings.LocationKind == LocationKind.Exact ? "" : ctx.Uri;
        string uri = target.Uri + UriNormalizer.Escape(rest);
        return args.Length == 0 ? uri : target.Uri.Contains('?') ? uri + "&" + ctx.Args : uri + args;
    }

    private sealed class NonDisposingStreamContent(Stream stream, long? length) : HttpContent
    {
        protected override bool TryComputeLength(out long value)
        {
            value = length ?? -1;
            return length.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => stream.CopyToAsync(target);

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken token) => stream.CopyToAsync(target, token);
    }
}
