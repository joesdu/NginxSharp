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
        UpstreamPeer? peer = target.Upstream.Select(ctx, new HashSet<UpstreamPeer>());
        if (peer is null)
        {
            return new Finish(StatusCodes.Status502BadGateway);
        }

        string path = BuildUpstreamUri(ctx, settings, target);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{target.Scheme}://{peer.Address}{path}"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Options.Set(UpstreamClients.ConnectTimeoutKey, TimeSpan.FromSeconds(60));
        request.Content = new NonDisposingStreamContent(ctx.Request.Body, ctx.Request.ContentLength);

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

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Http.RequestAborted);
        cts.CancelAfter(settings.ReadTimeout);
        HttpResponseMessage upstream;
        try
        {
            upstream = await ctx.Config.Clients.Get(target.Scheme == "https").SendAsync(request, cts.Token);
        }
        catch (OperationCanceledException) when (ctx.Aborted)
        {
            peer.Release(false);
            ctx.Status = 499;
            return Handled.Instance;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            peer.Release(true);
            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"grpc upstream request failed: {ex.Message}", ctx);
            return new Finish(StatusCodes.Status502BadGateway);
        }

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
