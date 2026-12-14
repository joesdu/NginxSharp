using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Upstreams;

namespace NginxSharp.Server.Modules.Proxy;

/// <summary>The <c>proxy_pass</c> content handler: forwards the request to an upstream and streams the response back.</summary>
public static class ProxyHandler
{
    private static readonly HashSet<string> HopByHop =
    [
with(StringComparer.OrdinalIgnoreCase),         "Connection", "Keep-Alive", "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host",
    ];

    private static readonly HashSet<string> DefaultHiddenResponseHeaders =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Date", "Server", "X-Pad", "X-Accel-Expires", "X-Accel-Redirect", "X-Accel-Limit-Rate", "X-Accel-Buffering", "X-Accel-Charset",
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "Trailer", "TE",
    ];

    private static readonly HashSet<string> IdempotentMethods = [with(StringComparer.OrdinalIgnoreCase), "GET", "HEAD", "PUT", "DELETE", "OPTIONS", "TRACE"];

    public static async Task<PhaseResult> HandleAsync(RequestContext ctx, ProxySettings p)
    {
        ProxyTarget? target = p.StaticTarget;
        if (target is null)
        {
            (ProxyTarget? parsed, string? error) = ctx.Config.Upstreams.Parse(p.Target.Evaluate(ctx));
            if (parsed is null)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, error ?? "invalid proxy_pass", ctx);
                return new Finish(StatusCodes.Status500InternalServerError);
            }

            target = parsed;
        }

        ctx.ProxyHost = target.ProxyHost;
        ctx.ProxyPort = target.ProxyPort;
        string pathAndQuery = BuildUpstreamUri(ctx, p, target);
        string method = p.Method?.Evaluate(ctx) ?? ctx.Method;
        bool upgrade = ctx.Http.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true };

        RequestBody body = await PrepareBodyAsync(ctx, p);
        var tried = new HashSet<UpstreamPeer>();
        long started = Stopwatch.GetTimestamp();
        int maxTries = p.NextUpstreamTries > 0 ? Math.Min(p.NextUpstreamTries, target.Upstream.PeerCount) : target.Upstream.PeerCount;
        List<string> addrs = [];
        List<string> statuses = [];
        List<string> times = [];

        while (true)
        {
            UpstreamPeer? peer = target.Upstream.Select(ctx, tried);
            if (peer is null)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"no live upstreams while connecting to upstream, upstream: \"{target.Scheme}://{target.Upstream.Name}{pathAndQuery}\"", ctx);
                addrs.Add(target.Upstream.Name);
                statuses.Add("502");
                times.Add("0.000");
                SetUpstreamVars(ctx, addrs, statuses, times, []);
                return new Finish(StatusCodes.Status502BadGateway);
            }

            _ = tried.Add(peer);
            addrs.Add(peer.Address);
            long attemptStart = Stopwatch.GetTimestamp();
            List<string> connectTimes = [];
            using CancellationTokenSource cts = p.IgnoreClientAbort ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ctx.Http.RequestAborted);
            using HttpRequestMessage request = BuildRequest(ctx, p, target, peer, method, pathAndQuery, body, upgrade, t => connectTimes.Add(Seconds(t)), cts);
            cts.CancelAfter(p.ReadTimeout);

            HttpResponseMessage? response = null;
            NextUpstreamConditions? failure = null;
            string? failureMessage = null;
            try
            {
                response = await ctx.Config.Clients.Get(p.SslVerify).SendAsync(request, cts.Token);
                cts.CancelAfter(Timeout.Infinite);
            }
            catch (Exception ex) when (ex.GetBaseException() is BadHttpRequestException)
            {
                peer.Release(false);
                return new Finish(((BadHttpRequestException)ex.GetBaseException()).StatusCode);
            }
            catch (Exception ex) when (ctx.Aborted && !p.IgnoreClientAbort && ex is OperationCanceledException or IOException or HttpRequestException)
            {
                peer.Release(false);
                ctx.Status = 499;
                return Handled.Instance;
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException or IOException)
            {
                bool timeout = ex is TimeoutException or OperationCanceledException || ex.GetBaseException() is TimeoutException;
                failure = timeout ? NextUpstreamConditions.Timeout : NextUpstreamConditions.Error;
                failureMessage = timeout
                    ? "upstream timed out while sending request or waiting for upstream headers"
                    : $"connect() failed ({Describe(ex)}) while connecting to upstream";
            }

            string elapsed = Seconds(Stopwatch.GetElapsedTime(attemptStart));
            if (failure is { } f)
            {
                peer.Release(true);
                statuses.Add(f == NextUpstreamConditions.Timeout ? "504" : "502");
                times.Add(elapsed);
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"{failureMessage}, upstream: \"{target.Scheme}://{peer.Address}{pathAndQuery}\"", ctx);
                if (CanRetry(ctx, p, f, method, body, tried.Count, maxTries, started))
                {
                    continue;
                }

                SetUpstreamVars(ctx, addrs, statuses, times, connectTimes);
                return new Finish(f == NextUpstreamConditions.Timeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway);
            }

            int status = (int)response!.StatusCode;
            statuses.Add(status.ToString(CultureInfo.InvariantCulture));
            times.Add(elapsed);
            NextUpstreamConditions statusCondition = StatusCondition(status);
            if (statusCondition != NextUpstreamConditions.Off && p.NextUpstream.HasFlag(statusCondition) &&
                CanRetry(ctx, p, statusCondition, method, body, tried.Count, maxTries, started))
            {
                response.Dispose();
                peer.Release(status is 500 or 502 or 503 or 504 or 429);
                continue;
            }

            SetUpstreamVars(ctx, addrs, statuses, times, connectTimes);
            ctx.UpstreamHeaderTime = elapsed;
            try
            {
                return await SendResponseAsync(ctx, p, target, response, upgrade);
            }
            finally
            {
                ctx.UpstreamResponseTime = string.Join(", ", times.Take(times.Count - 1).Append(Seconds(Stopwatch.GetElapsedTime(attemptStart))));
                peer.Release(false);
                response.Dispose();
            }
        }
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture);

    private static string Describe(Exception ex)
    {
        Exception inner = ex;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        return inner is System.Net.Sockets.SocketException se ? $"{(int)se.SocketErrorCode}: {se.Message}" : inner.Message;
    }

    private static void SetUpstreamVars(RequestContext ctx, List<string> addrs, List<string> statuses, List<string> times, List<string> connect)
    {
        ctx.UpstreamAddr = string.Join(", ", addrs);
        ctx.UpstreamStatus = string.Join(", ", statuses);
        ctx.UpstreamResponseTime = string.Join(", ", times);
        ctx.UpstreamConnectTime = connect.Count > 0 ? string.Join(", ", connect) : "-";
    }

    private static NextUpstreamConditions StatusCondition(int status)
    {
        return status switch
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
    }

    private static bool CanRetry(RequestContext ctx, ProxySettings p, NextUpstreamConditions condition, string method, RequestBody body, int tries, int maxTries, long started)
    {
        if (!p.NextUpstream.HasFlag(condition) || tries >= maxTries || ctx.Aborted || !body.Replayable)
        {
            return false;
        }

        if (p.NextUpstreamTimeout > TimeSpan.Zero && Stopwatch.GetElapsedTime(started) >= p.NextUpstreamTimeout)
        {
            return false;
        }

        return IdempotentMethods.Contains(method) || p.NextUpstream.HasFlag(NextUpstreamConditions.NonIdempotent);
    }

    /// <summary>Computes the upstream request target following nginx's <c>proxy_pass</c> URI rules.</summary>
    public static string BuildUpstreamUri(RequestContext ctx, ProxySettings p, ProxyTarget target)
    {
        string args = string.IsNullOrEmpty(ctx.Args) ? "" : "?" + ctx.Args;
        if (target.Uri is null)
        {
            return !ctx.IsInternal && ctx.UriChanges == 0 && ctx.Args == OriginalArgs(ctx)
                ? ctx.RequestUri
                : UriNormalizer.Escape(ctx.Uri) + args;
        }

        if (!p.Target.IsConstant)
        {
            return target.Uri;
        }

        if (ctx.UriChanges > 0 && ctx.LocationRewritten)
        {
            return UriNormalizer.Escape(ctx.Uri) + args;
        }

        string rest = p.LocationKind is LocationKind.Prefix or LocationKind.PrefixNoRegex && ctx.Uri.StartsWith(p.LocationPrefix, StringComparison.OrdinalIgnoreCase)
            ? ctx.Uri[p.LocationPrefix.Length..]
            : p.LocationKind == LocationKind.Exact ? "" : ctx.Uri;
        string uri = target.Uri + UriNormalizer.Escape(rest);
        if (args.Length > 0)
        {
            uri += target.Uri.Contains('?', StringComparison.Ordinal) ? "&" + ctx.Args : args;
        }

        return uri;
    }

    private static string? OriginalArgs(RequestContext ctx)
    {
        int q = ctx.RequestUri.IndexOf('?', StringComparison.Ordinal);
        return q >= 0 ? ctx.RequestUri[(q + 1)..] : null;
    }

    private sealed record RequestBody(bool Present, bool Replayable, Stream? Stream, string? Fixed, long? Length);

    private static async Task<RequestBody> PrepareBodyAsync(RequestContext ctx, ProxySettings p)
    {
        if (p.SetBody is not null)
        {
            return new RequestBody(true, true, null, p.SetBody.Evaluate(ctx), null);
        }

        HttpRequest request = ctx.Request;
        bool hasBody = p.PassRequestBody && (request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0 ||
            (request.ContentLength is null && ctx.Http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true));
        if (!hasBody)
        {
            return new RequestBody(false, true, null, null, null);
        }

        // HTTP/1.0 has no chunked framing for an unknown-length upload.
        if (!p.RequestBuffering && (request.ContentLength.HasValue || p.HttpVersion >= HttpVersion.Version11))
        {
            return new RequestBody(true, false, request.Body, null, request.ContentLength);
        }

        request.EnableBuffering(64 * 1024, ctx.Location.ClientMaxBodySize > 0 ? ctx.Location.ClientMaxBodySize : long.MaxValue);
        await TransferAsync(request.Body, Stream.Null, p.ClientBodyTimeout, Timeout.InfiniteTimeSpan, ctx.Http.RequestAborted, clientUpload: true);
        request.Body.Position = 0;
        return new RequestBody(true, true, request.Body, null, request.Body.Length);
    }

    private static HttpRequestMessage BuildRequest(RequestContext ctx, ProxySettings p, ProxyTarget target, UpstreamPeer peer, string method, string pathAndQuery, RequestBody body, bool upgrade, Action<TimeSpan> connected, CancellationTokenSource deadline)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), new Uri($"{target.Scheme}://{peer.Address}{pathAndQuery}"))
        {
            Version = upgrade ? HttpVersion.Version11 : p.HttpVersion,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Options.Set(UpstreamClients.ConnectTimeoutKey, p.ConnectTimeout);
        request.Options.Set(UpstreamClients.ConnectedKey, connected);

        if (body.Present)
        {
            if (body.Replayable && body.Stream is not null)
            {
                body.Stream.Position = 0;
            }

            request.Content = new UploadContent(body, p, deadline);
        }

        var overridden = new HashSet<string>(p.SetHeaders.Select(h => h.Name), StringComparer.OrdinalIgnoreCase);
        if (p.PassRequestHeaders)
        {
            foreach ((string? name, Microsoft.Extensions.Primitives.StringValues values) in ctx.Request.Headers)
            {
                if (name.StartsWith(':') || HopByHop.Contains(name) || overridden.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                AddHeader(request, name, values.ToString());
            }
        }

        foreach ((string? name, Variables.ComplexValue? valueTemplate) in p.SetHeaders)
        {
            string value = valueTemplate.Evaluate(ctx);
            // Derive framing from the outgoing body, not client-controlled header values.
            if (value.Length == 0 || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Host = value;
            }
            else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Equals("close", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.ConnectionClose = !upgrade;
                }
                else
                {
                    _ = request.Headers.TryAddWithoutValidation("Connection", value);
                }
            }
            else
            {
                AddHeader(request, name, value);
            }
        }

        return request;
    }

    private static void AddHeader(HttpRequestMessage request, string name, string value)
    {
        if (request.Headers.TryAddWithoutValidation(name, value))
        {
            return;
        }

        _ = (request.Content?.Headers.TryAddWithoutValidation(name, value));
    }

    private static async Task<PhaseResult> SendResponseAsync(RequestContext ctx, ProxySettings p, ProxyTarget target, HttpResponseMessage upstream, bool upgrade)
    {
        int status = (int)upstream.StatusCode;
        ctx.UpstreamResponse = upstream;

        if (upstream.Headers.TryGetValues("X-Accel-Redirect", out IEnumerable<string>? accel) && accel.FirstOrDefault() is { Length: > 0 } accelUri && !ctx.Response.HasStarted)
        {
            if (accelUri.StartsWith('@') && ctx.Server.Named.TryGetValue(accelUri, out LocationConfig? named))
            {
                return new NamedRedirect(named);
            }

            int q = accelUri.IndexOf('?', StringComparison.Ordinal);
            ctx.Method = ctx.Method == "HEAD" ? "HEAD" : "GET";
            return new InternalRedirect(UriNormalizer.Normalize(q >= 0 ? accelUri[..q] : accelUri, true) ?? "/", q >= 0 ? accelUri[(q + 1)..] : null);
        }

        if (p.InterceptErrors && status >= 300 && ctx.Location.ErrorPages.ContainsKey(status))
        {
            return new Finish(status);
        }

        HttpResponse response = ctx.Response;
        response.StatusCode = ctx.OverrideStatus ?? status;
        ctx.Status = response.StatusCode;
        CopyHeaders(ctx, p, target, upstream.Headers, status == 101);
        CopyHeaders(ctx, p, target, upstream.Content.Headers, false);

        if (status == 101 && upgrade)
        {
            await TunnelAsync(ctx, upstream, p);
            return Handled.Instance;
        }

        if (ctx.Method == "HEAD")
        {
            return Handled.Instance;
        }

        CancellationToken token = p.IgnoreClientAbort ? CancellationToken.None : ctx.Http.RequestAborted;
        await using Stream source = await upstream.Content.ReadAsStreamAsync(token);
        bool streaming = !p.Buffering ||
            string.Equals(upstream.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase) ||
            (upstream.Headers.TryGetValues("X-Accel-Buffering", out IEnumerable<string>? values) && values.Contains("no", StringComparer.OrdinalIgnoreCase));
        try
        {
            if (!streaming)
            {
                // The spool moves the entire prefix to disk, not just the bytes above the memory threshold.
                int limit = p.MaxTempFileSize == 0 ? p.BufferSize : p.MaxTempFileSize;
                await using var spool = new FileBufferingReadStream(source, Math.Min(p.BufferSize, limit), limit, p.GetTempDirectory);
                await TransferAsync(spool, Stream.Null, p.ReadTimeout, Timeout.InfiniteTimeSpan, token, limit: limit);
                spool.Position = 0;
                await TransferAsync(spool, response.Body, Timeout.InfiniteTimeSpan, ctx.Location.SendTimeout, token, limit: spool.Length);
                if (spool.Length < limit)
                {
                    return Handled.Instance;
                }
            }

            using var flush = CancellationTokenSource.CreateLinkedTokenSource(token);
            flush.CancelAfter(ctx.Location.SendTimeout);
            await response.Body.FlushAsync(flush.Token);
            flush.CancelAfter(Timeout.Infinite);
            await TransferAsync(source, response.Body, p.ReadTimeout, ctx.Location.SendTimeout, token, flushEach: true);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or UnauthorizedAccessException)
        {
            if (ctx.Aborted)
            {
                ctx.Status = 499;
                return Handled.Instance;
            }

            bool timeout = ex is OperationCanceledException;
            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, timeout ? "proxy response timed out" : "proxy response transfer failed", ctx);
            if (!response.HasStarted)
            {
                response.Clear();
                return new Finish(timeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway);
            }

            ctx.Http.Abort();
        }

        return Handled.Instance;
    }

    private static void CopyHeaders(RequestContext ctx, ProxySettings p, ProxyTarget target, HttpHeaders headers, bool upgrade)
    {
        HttpResponse response = ctx.Response;
        foreach ((string? name, IEnumerable<string>? values) in headers)
        {
            if (upgrade && (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)))
            {
                response.Headers[name] = string.Join(", ", values);
                continue;
            }

            if (p.HideHeaders.Contains(name) || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] value = values.ToArray();
            if (name.Equals("Location", StringComparison.OrdinalIgnoreCase) || name.Equals("Refresh", StringComparison.OrdinalIgnoreCase))
            {
                value = [.. value.Select(v => RewriteRedirect(ctx, p, target, v, name.Equals("Refresh", StringComparison.OrdinalIgnoreCase)))];
            }

            response.Headers.Append(name, value);
        }
    }

    public static HashSet<string> BuildHiddenHeaders(IEnumerable<string> hide, IEnumerable<string> pass)
    {
        var set = new HashSet<string>(DefaultHiddenResponseHeaders, StringComparer.OrdinalIgnoreCase);
        set.UnionWith(hide);
        set.ExceptWith(pass);
        set.UnionWith(["Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Trailer", "TE"]);
        return set;
    }

    private static string RewriteRedirect(RequestContext ctx, ProxySettings p, ProxyTarget target, string value, bool refresh)
    {
        int prefixLength = 0;
        if (refresh)
        {
            int idx = value.IndexOf("url=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return value;
            }

            prefixLength = idx + 4;
        }

        string url = value[prefixLength..];
        if (p.Redirects is null)
        {
            return value;
        }

        foreach (ProxyRedirectRule rule in p.Redirects)
        {
            if (rule.Regex is not null)
            {
                Match match = rule.Regex.Match(url);
                if (match.Success)
                {
                    ctx.SetCaptures(rule.Regex, match);
                    return value[..prefixLength] + rule.Replacement.Evaluate(ctx) + url[(match.Index + match.Length)..];
                }

                continue;
            }

            string prefix = rule.Prefix?.Evaluate(ctx) ?? DefaultRedirectPrefix(target);
            if (url.StartsWith(prefix, StringComparison.Ordinal))
            {
                return value[..prefixLength] + rule.Replacement.Evaluate(ctx) + url[prefix.Length..];
            }
        }

        return value;
    }

    public static string DefaultRedirectPrefix(ProxyTarget target) => $"{target.Scheme}://{target.ProxyHost}{target.Uri ?? "/"}";

    private static async Task TunnelAsync(RequestContext ctx, HttpResponseMessage upstream, ProxySettings p)
    {
        IHttpUpgradeFeature feature = ctx.Http.Features.Get<IHttpUpgradeFeature>()!;
        await using Stream upstreamStream = await upstream.Content.ReadAsStreamAsync();
        await using Stream clientStream = await feature.UpgradeAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Http.RequestAborted);
        Task a = TransferAsync(clientStream, upstreamStream, Timeout.InfiniteTimeSpan, p.SendTimeout, cts.Token);
        Task b = TransferAsync(upstreamStream, clientStream, p.ReadTimeout, ctx.Location.SendTimeout, cts.Token);
        _ = await Task.WhenAny(a, b);
        await cts.CancelAsync();
        try
        {
            await Task.WhenAll(a, b);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task TransferAsync(Stream from, Stream to, TimeSpan readTimeout, TimeSpan writeTimeout,
        CancellationToken token, bool clientUpload = false, bool flushEach = false, long limit = long.MaxValue)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (limit > 0)
            {
                idle.CancelAfter(readTimeout);
                int read;
                try
                {
                    read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(limit, buffer.Length)), idle.Token);
                }
                catch (OperationCanceledException) when (clientUpload && !token.IsCancellationRequested)
                {
                    throw new BadHttpRequestException("client body timed out", StatusCodes.Status408RequestTimeout);
                }

                if (read == 0)
                {
                    break;
                }

                limit -= read;
                idle.CancelAfter(writeTimeout);
                await to.WriteAsync(buffer.AsMemory(0, read), idle.Token);
                if (flushEach)
                {
                    idle.CancelAfter(writeTimeout);
                    await to.FlushAsync(idle.Token);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Borrow the request stream so disposing a failed attempt does not close it for retries.
    private sealed class UploadContent(RequestBody body, ProxySettings settings, CancellationTokenSource deadline) : HttpContent
    {
        private readonly byte[]? _fixed = body.Fixed is null ? null : System.Text.Encoding.UTF8.GetBytes(body.Fixed);

        protected override bool TryComputeLength(out long length)
        {
            length = _fixed?.LongLength ?? body.Length ?? -1;
            return length >= 0;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, deadline.Token);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            deadline.CancelAfter(Timeout.Infinite);
            using MemoryStream? fixedBody = _fixed is null ? null : new MemoryStream(_fixed);
            await TransferAsync(fixedBody ?? body.Stream!, stream,
                body.Replayable ? Timeout.InfiniteTimeSpan : settings.ClientBodyTimeout,
                settings.SendTimeout, token, clientUpload: !body.Replayable, flushEach: !body.Replayable);
            deadline.CancelAfter(settings.ReadTimeout);
        }
    }
}
