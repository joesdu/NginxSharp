using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Upstreams;

namespace NginxSharp.Server.Modules.Proxy;

/// <summary>The <c>proxy_pass</c> content handler: forwards the request to an upstream and streams the response back.</summary>
public static class ProxyHandler
{
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host",
    };

    private static readonly HashSet<string> DefaultHiddenResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Date", "Server", "X-Pad", "X-Accel-Expires", "X-Accel-Redirect", "X-Accel-Limit-Rate", "X-Accel-Buffering", "X-Accel-Charset",
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "Trailer", "TE",
    };

    private static readonly HashSet<string> IdempotentMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "PUT", "DELETE", "OPTIONS", "TRACE" };

    public static async Task<PhaseResult> HandleAsync(RequestContext ctx, ProxySettings p)
    {
        var target = p.StaticTarget;
        if (target is null)
        {
            var (parsed, error) = ctx.Config.Upstreams.Parse(p.Target.Evaluate(ctx));
            if (parsed is null)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, error ?? "invalid proxy_pass", ctx);
                return new Finish(StatusCodes.Status500InternalServerError);
            }

            target = parsed;
        }

        ctx.ProxyHost = target.ProxyHost;
        ctx.ProxyPort = target.ProxyPort;
        var pathAndQuery = BuildUpstreamUri(ctx, p, target);
        var method = p.Method?.Evaluate(ctx) ?? ctx.Method;
        var upgrade = ctx.Http.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true };

        var body = await PrepareBodyAsync(ctx, p);
        var tried = new HashSet<UpstreamPeer>();
        var started = Stopwatch.GetTimestamp();
        var maxTries = p.NextUpstreamTries > 0 ? p.NextUpstreamTries : int.MaxValue;
        List<string> addrs = [];
        List<string> statuses = [];
        List<string> times = [];

        while (true)
        {
            var peer = target.Upstream.Select(ctx, tried);
            if (peer is null)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"no live upstreams while connecting to upstream, upstream: \"{target.Scheme}://{target.Upstream.Name}{pathAndQuery}\"", ctx);
                addrs.Add(target.Upstream.Name);
                statuses.Add("502");
                times.Add("0.000");
                SetUpstreamVars(ctx, addrs, statuses, times, []);
                return new Finish(StatusCodes.Status502BadGateway);
            }

            tried.Add(peer);
            addrs.Add(peer.Address);
            var attemptStart = Stopwatch.GetTimestamp();
            List<string> connectTimes = [];
            using var request = BuildRequest(ctx, p, target, peer, method, pathAndQuery, body, upgrade, t => connectTimes.Add(Seconds(t)));
            using var cts = p.IgnoreClientAbort ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ctx.Http.RequestAborted);
            cts.CancelAfter(p.ReadTimeout + p.ConnectTimeout);

            HttpResponseMessage? response = null;
            NextUpstreamConditions? failure = null;
            string? failureMessage = null;
            try
            {
                response = await ctx.Config.Clients.Get(p.SslVerify).SendAsync(request, cts.Token);
                cts.CancelAfter(Timeout.Infinite);
            }
            catch (OperationCanceledException) when (ctx.Aborted && !p.IgnoreClientAbort)
            {
                peer.Release(false);
                ctx.Status = 499;
                return Handled.Instance;
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException or IOException)
            {
                var timeout = ex is TimeoutException or OperationCanceledException || ex.InnerException is TimeoutException;
                failure = timeout ? NextUpstreamConditions.Timeout : NextUpstreamConditions.Error;
                failureMessage = timeout
                    ? "upstream timed out (110: Connection timed out) while connecting to upstream"
                    : $"connect() failed ({Describe(ex)}) while connecting to upstream";
            }

            var elapsed = Seconds(Stopwatch.GetElapsedTime(attemptStart));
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

            var status = (int)response!.StatusCode;
            statuses.Add(status.ToString(CultureInfo.InvariantCulture));
            times.Add(elapsed);
            var statusCondition = StatusCondition(status);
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
                if (status != 101)
                {
                    response.Dispose();
                }
            }
        }
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture);

    private static string Describe(Exception ex)
    {
        var inner = ex;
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

    private static NextUpstreamConditions StatusCondition(int status) => status switch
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
        var args = string.IsNullOrEmpty(ctx.Args) ? "" : "?" + ctx.Args;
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

        var rest = p.LocationKind is LocationKind.Prefix or LocationKind.PrefixNoRegex && ctx.Uri.StartsWith(p.LocationPrefix, StringComparison.OrdinalIgnoreCase)
            ? ctx.Uri[p.LocationPrefix.Length..]
            : p.LocationKind == LocationKind.Exact ? "" : ctx.Uri;
        var uri = target.Uri + UriNormalizer.Escape(rest);
        if (args.Length > 0)
        {
            uri += target.Uri.Contains('?', StringComparison.Ordinal) ? "&" + ctx.Args : args;
        }

        return uri;
    }

    private static string? OriginalArgs(RequestContext ctx)
    {
        var q = ctx.RequestUri.IndexOf('?', StringComparison.Ordinal);
        return q >= 0 ? ctx.RequestUri[(q + 1)..] : null;
    }

    private sealed record RequestBody(bool Present, bool Replayable, Stream? Stream, string? Fixed, long? Length);

    private static async Task<RequestBody> PrepareBodyAsync(RequestContext ctx, ProxySettings p)
    {
        if (p.SetBody is not null)
        {
            return new RequestBody(true, true, null, p.SetBody.Evaluate(ctx), null);
        }

        var request = ctx.Request;
        var hasBody = p.PassRequestBody && (request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0 ||
            (request.ContentLength is null && ctx.Http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true));
        if (!hasBody)
        {
            return new RequestBody(false, true, null, null, null);
        }

        if (!p.RequestBuffering)
        {
            return new RequestBody(true, false, request.Body, null, request.ContentLength);
        }

        request.EnableBuffering(64 * 1024, ctx.Location.ClientMaxBodySize > 0 ? ctx.Location.ClientMaxBodySize : long.MaxValue);
        await request.Body.CopyToAsync(Stream.Null, ctx.Http.RequestAborted);
        request.Body.Position = 0;
        return new RequestBody(true, true, request.Body, null, request.Body.Length);
    }

    private static HttpRequestMessage BuildRequest(RequestContext ctx, ProxySettings p, ProxyTarget target, UpstreamPeer peer, string method, string pathAndQuery, RequestBody body, bool upgrade, Action<TimeSpan> connected)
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
            if (body.Fixed is not null)
            {
                request.Content = new StringContent(body.Fixed);
                request.Content.Headers.ContentType = null;
            }
            else
            {
                if (body.Replayable)
                {
                    body.Stream!.Position = 0;
                }

                request.Content = new StreamContent(new NonDisposingStream(body.Stream!));
                if (body.Length is { } len)
                {
                    request.Content.Headers.ContentLength = len;
                }
            }
        }

        var overridden = new HashSet<string>(p.SetHeaders.Select(h => h.Name), StringComparer.OrdinalIgnoreCase);
        if (p.PassRequestHeaders)
        {
            foreach (var (name, values) in ctx.Request.Headers)
            {
                if (name.StartsWith(':') || HopByHop.Contains(name) || overridden.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                AddHeader(request, name, values.ToString());
            }
        }

        foreach (var (name, valueTemplate) in p.SetHeaders)
        {
            var value = valueTemplate.Evaluate(ctx);
            if (value.Length == 0)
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
                    request.Headers.TryAddWithoutValidation("Connection", value);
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

        request.Content?.Headers.TryAddWithoutValidation(name, value);
    }

    private static async Task<PhaseResult> SendResponseAsync(RequestContext ctx, ProxySettings p, ProxyTarget target, HttpResponseMessage upstream, bool upgrade)
    {
        var status = (int)upstream.StatusCode;
        ctx.UpstreamResponse = upstream;

        if (upstream.Headers.TryGetValues("X-Accel-Redirect", out var accel) && accel.FirstOrDefault() is { Length: > 0 } accelUri && !ctx.Response.HasStarted)
        {
            if (accelUri.StartsWith('@') && ctx.Server.Named.TryGetValue(accelUri, out var named))
            {
                return new NamedRedirect(named);
            }

            var q = accelUri.IndexOf('?', StringComparison.Ordinal);
            ctx.Method = ctx.Method == "HEAD" ? "HEAD" : "GET";
            return new InternalRedirect(UriNormalizer.Normalize(q >= 0 ? accelUri[..q] : accelUri, true) ?? "/", q >= 0 ? accelUri[(q + 1)..] : null);
        }

        if (p.InterceptErrors && status >= 300 && ctx.Location.ErrorPages.ContainsKey(status))
        {
            return new Finish(status);
        }

        var response = ctx.Response;
        response.StatusCode = ctx.OverrideStatus ?? status;
        ctx.Status = response.StatusCode;
        CopyHeaders(ctx, p, target, upstream.Headers, status == 101);
        CopyHeaders(ctx, p, target, upstream.Content.Headers, false);

        if (status == 101 && upgrade)
        {
            await TunnelAsync(ctx, upstream);
            return Handled.Instance;
        }

        if (ctx.Method == "HEAD")
        {
            return Handled.Instance;
        }

        var token = p.IgnoreClientAbort ? CancellationToken.None : ctx.Http.RequestAborted;
        await using var source = await upstream.Content.ReadAsStreamAsync(token);
        var flushEach = !p.Buffering || (response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) ?? false);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                int read;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    readCts.CancelAfter(p.ReadTimeout);
                    try
                    {
                        read = await source.ReadAsync(buffer, readCts.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, "upstream timed out (110: Connection timed out) while reading upstream", ctx);
                        ctx.Http.Abort();
                        return Handled.Instance;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException)
                    {
                        ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, "upstream prematurely closed connection while reading upstream", ctx);
                        ctx.Http.Abort();
                        return Handled.Instance;
                    }
                }

                if (read == 0)
                {
                    break;
                }

                if (ctx.Aborted && !p.IgnoreClientAbort)
                {
                    ctx.Status = 499;
                    return Handled.Instance;
                }

                await response.Body.WriteAsync(buffer.AsMemory(0, read), token);
                if (flushEach)
                {
                    await response.Body.FlushAsync(token);
                }
            }
        }
        catch (OperationCanceledException) when (ctx.Aborted)
        {
            ctx.Status = 499;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        return Handled.Instance;
    }

    private static void CopyHeaders(RequestContext ctx, ProxySettings p, ProxyTarget target, HttpHeaders headers, bool upgrade)
    {
        var response = ctx.Response;
        foreach (var (name, values) in headers)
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

            var value = values.ToArray();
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
        var prefixLength = 0;
        if (refresh)
        {
            var idx = value.IndexOf("url=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return value;
            }

            prefixLength = idx + 4;
        }

        var url = value[prefixLength..];
        if (p.Redirects is null)
        {
            return value;
        }

        foreach (var rule in p.Redirects)
        {
            if (rule.Regex is not null)
            {
                var match = rule.Regex.Match(url);
                if (match.Success)
                {
                    ctx.SetCaptures(rule.Regex, match);
                    return value[..prefixLength] + rule.Replacement.Evaluate(ctx) + url[(match.Index + match.Length)..];
                }

                continue;
            }

            var prefix = rule.Prefix?.Evaluate(ctx) ?? DefaultRedirectPrefix(target);
            if (url.StartsWith(prefix, StringComparison.Ordinal))
            {
                return value[..prefixLength] + rule.Replacement.Evaluate(ctx) + url[prefix.Length..];
            }
        }

        return value;
    }

    public static string DefaultRedirectPrefix(ProxyTarget target) => $"{target.Scheme}://{target.ProxyHost}{target.Uri ?? "/"}";

    private static async Task TunnelAsync(RequestContext ctx, HttpResponseMessage upstream)
    {
        var feature = ctx.Http.Features.Get<IHttpUpgradeFeature>()!;
        await using var upstreamStream = await upstream.Content.ReadAsStreamAsync();
        await using var clientStream = await feature.UpgradeAsync();
        using var cts = new CancellationTokenSource();
        var a = Pump(clientStream, upstreamStream, cts.Token);
        var b = Pump(upstreamStream, clientStream, cts.Token);
        await Task.WhenAny(a, b);
        await cts.CancelAsync();
        try
        {
            await Task.WhenAll(a, b);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }

        upstream.Dispose();

        static async Task Pump(Stream from, Stream to, CancellationToken token)
        {
            try
            {
                await from.CopyToAsync(to, 16 * 1024, token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }
    }

    private sealed class NonDisposingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
