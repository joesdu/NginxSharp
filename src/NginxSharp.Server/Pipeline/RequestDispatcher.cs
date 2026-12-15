using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using System.Security.Cryptography.X509Certificates;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Modules.Access;
using NginxSharp.Server.Modules.Proxy;
using NginxSharp.Server.Modules.Grpc;
using NginxSharp.Server.Modules.Cgi;
using NginxSharp.Server.Modules.Rewrite;
using NginxSharp.Server.Modules.StaticFiles;
using NginxSharp.Server.Routing;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Pipeline;

/// <summary>Holds the active configuration generation; swapped atomically on reload.</summary>
public sealed class ConfigHolder(RuntimeConfig initial)
{
    internal StatusMetrics Metrics { get; } = new();

    public RuntimeConfig Current
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    } = initial;
}

/// <summary>Runs the nginx phase engine for every request accepted by Kestrel.</summary>
public sealed class RequestDispatcher(ConfigHolder holder)
{
    private const int MaxUriChanges = 10;

    public async Task HandleAsync(HttpContext http)
    {
        RuntimeConfig config = holder.Current;
        var ctx = new RequestContext(http, config) { Method = http.Request.Method };
        var body = new ResponseBodyStream(http.Response.Body, ctx);
        http.Response.Body = body;
        ctx.Body = body;
        http.Response.OnStarting(static state =>
        {
            HeadersFilter.Apply((RequestContext)state);
            return Task.CompletedTask;
        }, ctx);

        holder.Metrics.BeginRequest();
        try
        {
            ListenGroup? group = http.Connection.LocalIpAddress is null
                ? config.Http?.ListenGroups.FirstOrDefault(g => g.Listen.UnixPath is not null)
                : config.Http?.FindGroup(ctx.LocalAddress, http.Connection.LocalPort, null, HttpProtocol.IsHttp3(http.Request.Protocol));
            // AllowAlternateSchemes is server-wide. Only a PROXY h2c listener may
            // receive the original HTTPS :scheme; never infer TLS on this hop.
            if (HttpProtocol.IsHttp2(http.Request.Protocol))
            {
                bool tls = http.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() is not null;
                string expected = tls ? "https" : "http";
                if (http.Request.Scheme != expected)
                {
                    if (tls || group?.Listen.ProxyProtocol != true || http.Request.Scheme != "https")
                    {
                        http.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    http.Request.Scheme = expected;
                }
            }
            if (group is null)
            {
                http.Abort();
                return;
            }

            (ServerConfig? server, System.Text.RegularExpressions.Match? match, Util.PcreRegex? regex) = group.Find(ctx.RequestHost);
            ctx.Server = server;
            ctx.Location = server.DefaultLocation;
            if (!server.Http3 && HttpProtocol.IsHttp3(http.Request.Protocol))
            {
                // "http3 off": this server does not answer over QUIC; the client retries on TCP.
                http.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                return;
            }

            if (!ClientCertificateAllowed(http, server))
            {
                await SafeSpecialAsync(ctx, 495);
                return;
            }

            ctx.Location.RealIp?.Apply(ctx);
            if (match is not null)
            {
                ctx.SetCaptures(regex!, match);
            }

            PhaseResult result = !ctx.UriValid || ctx.Uri == "*" && ctx.Method != "OPTIONS"
                ? new Finish(StatusCodes.Status400BadRequest)
                : ctx.Method == "TRACE"
                    ? new Finish(StatusCodes.Status405MethodNotAllowed)
                    : await RunFromServerRewriteAsync(ctx);
            await DriveAsync(ctx, result);
        }
        catch (BadHttpRequestException ex)
        {
            if (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                config.ErrorLog.Log(DiagnosticLevel.Error, "client intended to send too large body", ctx);
            }

            await SafeSpecialAsync(ctx, ex.StatusCode);
        }
        catch (OperationCanceledException) when (ctx.Aborted)
        {
            ctx.Status = 499;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException && ctx.Aborted)
        {
            ctx.Status = 499;
        }
        catch (Exception ex)
        {
            config.ErrorLog.Log(DiagnosticLevel.Error, $"unhandled exception: {ex}", ctx.Server is null ? null : ctx);
            await SafeSpecialAsync(ctx, StatusCodes.Status500InternalServerError);
        }
        finally
        {
            try
            {
                await body.CompleteAsync();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
            finally
            {
                ctx.ConnectionLease?.Dispose();
                ctx.ConnectionLease = null;
                if (ctx.Status == 0)
                {
                    ctx.Status = http.Response.StatusCode;
                }

                if (ctx.Aborted && ctx.Status == 200 && !http.Response.HasStarted)
                {
                    ctx.Status = 499;
                }

                holder.Metrics.EndRequest(ctx);
            }

            WriteAccessLog(ctx);
        }
    }

    private static bool ClientCertificateAllowed(HttpContext http, ServerConfig server)
    {
        TlsSettings? tls = server.Tls;
        if (tls is null || tls.ClientCertificate == ClientCertificatePolicy.Off)
        {
            return true;
        }

        X509Certificate2? certificate = http.Connection.ClientCertificate;
        if (certificate is null)
        {
            return tls.ClientCertificate is ClientCertificatePolicy.Optional or ClientCertificatePolicy.OptionalNoCa;
        }

        return tls.ValidateClientCertificate(certificate);
    }

    private async Task DriveAsync(RequestContext ctx, PhaseResult result)
    {
        while (true)
        {
            switch (result)
            {
                case Handled:
                    return;

                case Next:
                    result = new Finish(StatusCodes.Status404NotFound);
                    break;

                case Finish finish:
                    PhaseResult? next = TryErrorPage(ctx, finish.StatusCode);
                    if (next is null)
                    {
                        await SendSpecialAsync(ctx, finish.StatusCode);
                        return;
                    }

                    result = next.Value;
                    break;

                case InternalRedirect redirect:
                    if (!CountUriChange(ctx, redirect.Uri))
                    {
                        await SendSpecialAsync(ctx, StatusCodes.Status500InternalServerError);
                        return;
                    }

                    ctx.Uri = redirect.Uri;
                    ctx.Args = string.IsNullOrEmpty(redirect.Args) ? null : redirect.Args;
                    ctx.IsInternal = true;
                    ctx.Location = ctx.Server.DefaultLocation;
                    ctx.Location.RealIp?.Apply(ctx);
                    result = await RunFromServerRewriteAsync(ctx);
                    break;

                case NamedRedirect named:
                    if (!CountUriChange(ctx, named.Location.Pattern))
                    {
                        await SendSpecialAsync(ctx, StatusCodes.Status500InternalServerError);
                        return;
                    }

                    ctx.IsInternal = true;
                    ctx.Location = named.Location;
                    result = await RunLocationAsync(ctx, find: false);
                    break;
            }
        }
    }

    private static bool CountUriChange(RequestContext ctx, string target)
    {
        if (++ctx.UriChanges <= MaxUriChanges)
        {
            return true;
        }

        ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"rewrite or internal redirection cycle while internally redirecting to \"{target}\"", ctx);
        return false;
    }

    private async Task<PhaseResult> RunFromServerRewriteAsync(RequestContext ctx)
    {
        if (!ctx.Server.Rewrite.IsEmpty)
        {
            RewriteOutcome outcome = RewriteEngine.Run(ctx, ctx.Server.Rewrite);
            if (outcome.Action == RewriteAction.Respond)
            {
                return await RespondAsync(ctx, outcome);
            }
        }

        return await RunLocationAsync(ctx, find: true);
    }

    private async Task<PhaseResult> RunLocationAsync(RequestContext ctx, bool find)
    {
        while (true)
        {
            if (find)
            {
                LocationTree tree = ctx.Server.Locations;
                LocationMatch match = tree.Find(ctx.Uri);
                if (match.Location?.Kind != LocationKind.Exact && tree.NeedsAutoRedirect(ctx.Uri))
                {
                    ctx.Response.Headers.Location = StaticFileHandler.BuildRedirect(ctx, UriNormalizer.Escape(ctx.Uri) + "/" + (string.IsNullOrEmpty(ctx.Args) ? "" : "?" + ctx.Args));
                    return new Finish(StatusCodes.Status301MovedPermanently);
                }

                ctx.Location = match.Location ?? ctx.Server.DefaultLocation;
                if (match.RegexMatch is not null)
                {
                    ctx.SetCaptures(match.Location!.Regex!, match.RegexMatch);
                }

                ctx.LocationRewritten = false;
            }

            find = true;
            ctx.Location.RealIp?.Apply(ctx);
            if (ctx.Location.Internal && !ctx.IsInternal)
            {
                return new Finish(StatusCodes.Status404NotFound);
            }

            long limit = ctx.Location.ClientMaxBodySize;
            if (ctx.Http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
            {
                sizeFeature.MaxRequestBodySize = limit > 0 ? limit : null;
            }

            if (limit > 0 && ctx.Request.ContentLength > limit)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"client intended to send too large body: {ctx.Request.ContentLength} bytes", ctx);
                return new Finish(StatusCodes.Status413PayloadTooLarge);
            }

            RewriteOutcome outcome = RewriteEngine.Run(ctx, ctx.Location.Rewrite);
            switch (outcome.Action)
            {
                case RewriteAction.Respond:
                    return await RespondAsync(ctx, outcome);
                case RewriteAction.Last:
                case RewriteAction.Continue when outcome.UriChanged:
                    if (!CountUriChange(ctx, ctx.Uri))
                    {
                        return new Finish(StatusCodes.Status500InternalServerError);
                    }

                    continue;
                case RewriteAction.Break:
                    ctx.LocationRewritten = outcome.UriChanged;
                    break;
            }

            break;
        }

        if (ctx.LimitReqStatus is null && ctx.Location.RateLimit is { } limits && !await limits.AllowAsync(ctx))
        {
            return new Finish(limits.Status);
        }

        if (ctx.LimitConnStatus is null && ctx.Location.ConnectionLimit is { } connections && !connections.TryAcquire(ctx))
        {
            return new Finish(connections.Status);
        }

        int access = AccessModule.Check(ctx);
        if (access != 0)
        {
            return new Finish(access);
        }

        if (ctx.Location.TryFiles is { } tryFiles)
        {
            PhaseResult tf = TryFiles(ctx, tryFiles);
            if (tf is not Next)
            {
                return tf;
            }
        }

        if (ctx.Location.StubStatus || ctx.Location.PrometheusMetrics)
        {
            return await StatusAsync(ctx);
        }

        if (ctx.Location.Grpc is { } grpc)
        {
            return await GrpcHandler.HandleAsync(ctx, grpc);
        }

        if (ctx.Location.Cgi is { } cgi)
        {
            return await CgiHandler.HandleAsync(ctx, cgi);
        }

        return ctx.Location.Proxy is { } proxy
            ? await ProxyCacheHandler.HandleAsync(ctx, proxy)
            : await StaticFileHandler.HandleAsync(ctx);
    }

    private async Task<PhaseResult> StatusAsync(RequestContext ctx)
    {
        bool prometheus = ctx.Location.PrometheusMetrics;
        if (prometheus && ctx.Method is not ("GET" or "HEAD"))
        {
            ctx.Response.Headers.Allow = "GET, HEAD";
            return new Finish(StatusCodes.Status405MethodNotAllowed);
        }

        byte[] body = System.Text.Encoding.UTF8.GetBytes(prometheus ? holder.Metrics.RenderPrometheus() : holder.Metrics.Render());
        ctx.Status = ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = prometheus ? "text/plain; version=0.0.4; charset=utf-8" : "text/plain";
        if (prometheus)
        {
            ctx.Response.Headers.CacheControl = "no-store";
        }
        ctx.Response.ContentLength = body.Length;
        if (ctx.Method != "HEAD")
        {
            await ctx.Response.Body.WriteAsync(body, ctx.Http.RequestAborted);
        }

        return Handled.Instance;
    }

    private static PhaseResult TryFiles(RequestContext ctx, TryFilesRule rule)
    {
        foreach (ComplexValue candidate in rule.Candidates)
        {
            string value = candidate.Evaluate(ctx);
            int q = value.IndexOf('?', StringComparison.Ordinal);
            string uri = q >= 0 ? value[..q] : value;
            if (uri.Length == 0 || StaticFileHandler.IsUnsafePath(uri))
            {
                continue;
            }

            string path = StaticFileHandler.MapPath(ctx, uri.StartsWith('/') ? uri : "/" + uri);
            bool exists = uri.EndsWith('/') ? Directory.Exists(path) : File.Exists(path);
            if (exists)
            {
                ctx.Uri = uri.StartsWith('/') ? uri : "/" + uri;
                ctx.RequestFilename = path;
                if (q >= 0)
                {
                    ctx.Args = value[(q + 1)..];
                }

                return Next.Instance;
            }
        }

        if (rule.FallbackStatus is { } status)
        {
            return new Finish(status);
        }

        if (rule.FallbackNamed is { } name)
        {
            if (ctx.Server.Named.TryGetValue(name, out LocationConfig? named))
            {
                return new NamedRedirect(named);
            }

            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"could not find named location \"{name}\"", ctx);
            return new Finish(StatusCodes.Status500InternalServerError);
        }

        string fallback = rule.Fallback.Evaluate(ctx);
        int qi = fallback.IndexOf('?', StringComparison.Ordinal);
        return qi >= 0
            ? new InternalRedirect(fallback[..qi], fallback[(qi + 1)..])
            : new InternalRedirect(fallback, ctx.Args);
    }

    private static async Task<PhaseResult> RespondAsync(RequestContext ctx, RewriteOutcome outcome)
    {
        if (outcome.Status == 444)
        {
            ctx.Status = 444;
            ctx.Http.Abort();
            return Handled.Instance;
        }

        if (outcome.Location is not null)
        {
            ctx.Response.Headers.Location = StaticFileHandler.BuildRedirect(ctx, outcome.Location);
            return new Finish(outcome.Status);
        }

        if (outcome.Text is null && outcome.Status >= 300)
        {
            return new Finish(outcome.Status);
        }

        string text = outcome.Text ?? "";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text);
        ctx.Status = outcome.Status;
        ctx.Response.StatusCode = outcome.Status;
        if (bytes.Length > 0 || outcome.Status is not (204 or 304))
        {
            ctx.Response.ContentType = ctx.Location.DefaultType;
            ctx.Response.ContentLength = bytes.Length;
        }

        if (ctx.Method != "HEAD" && bytes.Length > 0)
        {
            await ctx.Response.Body.WriteAsync(bytes, ctx.Http.RequestAborted);
        }

        return Handled.Instance;
    }

    private static PhaseResult? TryErrorPage(RequestContext ctx, int status)
    {
        if (ctx.Response.HasStarted || status is 444 or 499)
        {
            return null;
        }

        LocationConfig loc = ctx.Location;
        if (!loc.ErrorPages.TryGetValue(status, out ErrorPage? page) || (ctx.InErrorPage && !loc.RecursiveErrorPages))
        {
            return null;
        }

        ctx.InErrorPage = true;
        IHeaderDictionary headers = ctx.Response.Headers;
        _ = headers.Remove("Location");
        _ = headers.Remove("Content-Type");
        _ = headers.Remove("Content-Length");
        _ = headers.Remove("Content-Range");

        ctx.OverrideStatus = page.UseResponseStatus ? null : page.OverrideStatus ?? status;
        string target = page.Uri.Evaluate(ctx);
        if (target.StartsWith('@'))
        {
            if (ctx.Server.Named.TryGetValue(target, out LocationConfig? named))
            {
                return new NamedRedirect(named);
            }

            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"could not find named location \"{target}\"", ctx);
            return null;
        }

        if (RewriteProgram.IsAbsoluteUrl(target) || !target.StartsWith('/'))
        {
            headers.Location = target;
            int code = page.OverrideStatus is 301 or 302 or 303 or 307 or 308 ? page.OverrideStatus.Value : StatusCodes.Status302Found;
            ctx.OverrideStatus = null;
            return new Finish(code);
        }

        if (ctx.Method is not ("GET" or "HEAD"))
        {
            ctx.Method = "GET";
        }

        int q = target.IndexOf('?', StringComparison.Ordinal);
        return q >= 0 ? new InternalRedirect(target[..q], target[(q + 1)..]) : new InternalRedirect(target, null);
    }

    private static async Task SafeSpecialAsync(RequestContext ctx, int status)
    {
        try
        {
            if (ctx.Server is null)
            {
                ctx.Status = status;
                if (!ctx.Response.HasStarted)
                {
                    ctx.Response.StatusCode = status;
                }

                return;
            }

            await SendSpecialAsync(ctx, status);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private static async Task SendSpecialAsync(RequestContext ctx, int status)
    {
        HttpResponse response = ctx.Response;
        if (response.HasStarted)
        {
            ctx.Http.Abort();
            return;
        }

        if (status is 444)
        {
            ctx.Status = 444;
            ctx.Http.Abort();
            return;
        }

        int finalStatus = ctx.OverrideStatus is { } o && ctx.InErrorPage ? o : status;
        response.StatusCode = finalStatus;
        ctx.Status = finalStatus;
        if (status is 400 or 413 or 414 or 495 or 496 or 497 or 500 or 501)
        {
            response.Headers.Connection = "close";
        }

        if (!SpecialResponses.HasBody(finalStatus))
        {
            return;
        }

        byte[] page = SpecialResponses.Page(finalStatus, ctx.Location?.ServerTokens ?? "on");
        response.ContentType = "text/html";
        response.ContentLength = page.Length;
        if (ctx.Method != "HEAD")
        {
            await response.Body.WriteAsync(page, ctx.Http.RequestAborted);
        }
    }

    private static void WriteAccessLog(RequestContext ctx)
    {
        AccessLogTarget[]? targets = ctx.Location?.AccessLogs ?? ctx.Server?.DefaultLocation.AccessLogs;
        if (targets is null)
        {
            return;
        }

        foreach (AccessLogTarget target in targets)
        {
            if (target.Writer is null)
            {
                continue;
            }

            if (target.Condition is { } condition && condition.Evaluate(ctx) is "" or "0")
            {
                continue;
            }

            target.Writer.Write(target.Format.Render(ctx));
        }
    }
}
