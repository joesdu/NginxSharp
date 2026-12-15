using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules.Proxy;

internal static class ProxyCacheHandler
{
    private const string Status = "upstream_cache_status";
    private static readonly HashSet<string> Sensitive =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Authorization", "Proxy-Authorization", "Cookie", "X-Api-Key", "Range", "Upgrade", "Transfer-Encoding",
        "Cache-Control", "Pragma", "Expect", "X-HTTP-Method-Override",
    ];

    public static Task<PhaseResult> HandleAsync(RequestContext ctx, ProxySettings proxy)
    {
        if (ctx.Location.ProxyCache is not { } cache)
        {
            return ProxyHandler.HandleAsync(ctx, proxy);
        }

        if (proxy.StaticTarget is not { } target || !proxy.Buffering || proxy.Method is not null || proxy.SetBody is not null ||
            ctx.Method != "GET" || ctx.Request.Method != "GET" || ctx.IsInternal || ctx.OverrideStatus is not null || ctx.Aborted ||
            ctx.Request.ContentLength > 0 || ctx.Http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true ||
            ctx.Http.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true ||
            ctx.Request.Headers.Keys.Any(UnsafeHeader) || proxy.SetHeaders.Any(h => UnsafeHeader(h.Name)))
        {
            ctx.SetVariable(Status, "BYPASS");
            return ProxyHandler.HandleAsync(ctx, proxy);
        }

        ctx.ProxyHost = target.ProxyHost;
        ctx.ProxyPort = target.ProxyPort;
        if (Matches(ctx, cache.Bypass))
        {
            ctx.SetVariable(Status, "BYPASS");
            return ProxyHandler.HandleAsync(ctx, proxy);
        }

        string key = BuildKey(ctx, proxy, target, cache);
        if (cache.Zone.Get(key) is { } hit)
        {
            return ReplayAsync(ctx, hit);
        }

        ctx.SetVariable(Status, "MISS");
        return cache.CacheLock ? LockedMissAsync(ctx, proxy, cache, key) : CaptureAsync(ctx, proxy, cache, key);
    }

    private static async Task<PhaseResult> LockedMissAsync(RequestContext ctx, ProxySettings proxy, ProxyCacheSettings cache, string key)
    {
        CancellationToken token = ctx.Http.RequestAborted;
        if (!await cache.Zone.TryLockAsync(key, cache.LockTimeout, token))
        {
            // Timeout or saturation: proxy independently without publishing a competing response.
            token.ThrowIfCancellationRequested();
            return await ProxyHandler.HandleAsync(ctx, proxy);
        }

        CachedResponse? hit;
        try
        {
            token.ThrowIfCancellationRequested();
            // Only the normal cache admission path can make a response visible to waiters.
            hit = cache.Zone.Get(key);
            if (hit is null)
            {
                return await CaptureAsync(ctx, proxy, cache, key);
            }
        }
        finally
        {
            cache.Zone.Unlock(key);
        }

        return await ReplayAsync(ctx, hit);
    }

    private static bool UnsafeHeader(string name) => Sensitive.Contains(name) || name.StartsWith("If-", StringComparison.OrdinalIgnoreCase);

    private static bool Matches(RequestContext ctx, ComplexValue[] rules) => rules.Any(rule => rule.Evaluate(ctx) is not ("" or "0"));

    private static string BuildKey(RequestContext ctx, ProxySettings proxy, ProxyTarget target, ProxyCacheSettings cache)
    {
        // A custom expression can partition the cache further, never remove isolation.
        var text = new StringBuilder();
        void Add(string value) => text.Append(value.Length).Append(':').Append(value);
        Add(ctx.Request.Scheme);
        Add(ctx.Request.Host.Value ?? "");
        Add(ctx.RequestUri);
        Add(ProxyHandler.BuildUpstreamUri(ctx, proxy, target));
        Add(cache.Key?.Evaluate(ctx) ?? "");
        foreach ((string _, ComplexValue? Value) in proxy.SetHeaders)
        {
            Add(Value.Evaluate(ctx));
        }

        foreach ((string? name, StringValues values) in ctx.Request.Headers)
        {
            Add(name);
            Add(values.ToString());
        }

        return cache.Partition + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static async Task<PhaseResult> ReplayAsync(RequestContext ctx, CachedResponse hit)
    {
        ctx.SetVariable(Status, "HIT");
        ctx.Status = ctx.Response.StatusCode = 200;
        foreach (KeyValuePair<string, StringValues> header in hit.Headers)
        {
            ctx.Response.Headers[header.Key] = header.Value;
        }

        ctx.Response.Headers.Age = ((long)Stopwatch.GetElapsedTime(hit.Started).TotalSeconds).ToString(CultureInfo.InvariantCulture);
        await ctx.Response.Body.WriteAsync(hit.Body, ctx.Http.RequestAborted);
        return Handled.Instance;
    }

    private static async Task<PhaseResult> CaptureAsync(RequestContext ctx, ProxySettings proxy, ProxyCacheSettings cache, string key)
    {
        Stream original = ctx.Response.Body;
        using var stream = new CaptureStream(original, ctx, cache);
        ctx.Response.Body = stream;
        try
        {
            PhaseResult result = await ProxyHandler.HandleAsync(ctx, proxy);
            if (result is Handled && !ctx.Aborted && ctx.Status == 200 && stream.Complete is { } response)
            {
                cache.Zone.Store(key, response);
            }

            return result;
        }
        finally
        {
            ctx.Response.Body = original;
        }
    }

    private static TimeSpan Lifetime(HttpResponseMessage upstream, TimeSpan valid)
    {
        HttpResponseHeaders headers = upstream.Headers;
        if (headers.Contains("Set-Cookie") || headers.Contains("Vary") || headers.Contains("Pragma") || headers.Contains("Age") ||
            headers.Contains("X-Accel-Expires") || headers.Contains("X-Accel-Buffering") || headers.Contains("WWW-Authenticate") || headers.Contains("Trailer") ||
            upstream.Content.Headers.Contains("Expires") || upstream.Content.Headers.Contains("Content-Range") ||
            upstream.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            return default;
        }

        if (headers.NonValidated.TryGetValues("Cache-Control", out HeaderStringValues values))
        {
            if (!CacheControlHeaderValue.TryParse(values.ToString(), out CacheControlHeaderValue? control) || control.NoStore || control.Private || control.NoCache ||
                control.Extensions.Count != 0 || control.MaxAge == TimeSpan.Zero || control.SharedMaxAge == TimeSpan.Zero)
            {
                return default;
            }

            if ((control.SharedMaxAge ?? control.MaxAge) is { } age)
            {
                TimeSpan elapsed = DateTimeOffset.UtcNow - (headers.Date ?? DateTimeOffset.UtcNow);
                TimeSpan remaining = age - (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);
                return valid == default || remaining < valid ? remaining : valid;
            }
        }

        return valid;
    }

    // Snapshot before the first write triggers gzip and per-request OnStarting filters.
    private sealed class CaptureStream(Stream inner, RequestContext ctx, ProxyCacheSettings cache) : Stream
    {
        private CachedResponse? _response;
        private int _written;
        private bool _started;

        public CachedResponse? Complete => _response is { } entry && _written == entry.Body.Length ? entry : null;

        private void Start()
        {
            if (ctx.Status != 200 || ctx.UpstreamResponse is not { StatusCode: System.Net.HttpStatusCode.OK } upstream ||
                ctx.Response.ContentLength is not (> 0 and <= 1024 * 1024) || Matches(ctx, cache.NoCache))
            {
                return;
            }

            TimeSpan ttl = Lifetime(upstream, cache.Valid);
            if (ttl <= TimeSpan.Zero)
            {
                return;
            }

            int length = (int)ctx.Response.ContentLength.Value;
            IHeaderDictionary headers = ctx.Response.Headers;
            long size = length + 512L + headers.Sum(h => 64L + 2L * (h.Key.Length + h.Value.ToString().Length));
            if (cache.Zone.Reserve(size))
            {
                _response = new CachedResponse(new byte[length], [.. headers], ctx.StartTimestamp, ttl, size);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                Start();
            }

            if (_response is { } entry && _written >= 0)
            {
                if (buffer.Length <= entry.Body.Length - _written)
                {
                    buffer.CopyTo(entry.Body.AsMemory(_written));
                    _written += buffer.Length;
                }
                else
                {
                    _written = -1;
                }
            }

            return inner.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _response is { } entry)
            {
                cache.Zone.Release(entry.Size);
                _response = null;
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
