using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules.Proxy;

internal static class ProxyCacheHandler
{
    private const string Status = "upstream_cache_status";
    private const StaleConditions ErrorConditions = StaleConditions.Error | StaleConditions.Timeout | StaleConditions.InvalidHeader |
        StaleConditions.Http500 | StaleConditions.Http502 | StaleConditions.Http503 | StaleConditions.Http504 |
        StaleConditions.Http403 | StaleConditions.Http404 | StaleConditions.Http429;

    private static readonly HashSet<string> Sensitive =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Authorization", "Proxy-Authorization", "Cookie", "X-Api-Key", "Range", "Upgrade", "Transfer-Encoding",
        "Cache-Control", "Pragma", "Expect", "X-HTTP-Method-Override",
    ];

    // Representation metadata of the stored body; a 304 never replaces these.
    private static readonly HashSet<string> BodyHeaders =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Content-Length", "Content-Type", "Content-Encoding", "Content-Range", "Transfer-Encoding",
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
        if (cache.Zone.Lookup(key) is { } entry)
        {
            return entry.IsFresh(DateTime.UtcNow) ? ServeAsync(ctx, proxy, cache, key, entry, "HIT") : StaleAsync(ctx, proxy, cache, key, entry);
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

        return await ServeAsync(ctx, proxy, cache, key, hit, "HIT");
    }

    /// <summary>
    /// An expired entry. With <c>updating</c> (or <c>stale-while-revalidate</c>) one request refreshes it, in the background
    /// when <c>proxy_cache_background_update</c> is on, while the others receive the stale response.
    /// </summary>
    private static async Task<PhaseResult> StaleAsync(RequestContext ctx, ProxySettings proxy, ProxyCacheSettings cache, string key, CachedResponse stale)
    {
        CancellationToken token = ctx.Http.RequestAborted;
        bool updating = !stale.MustRevalidate &&
            (cache.UseStale.HasFlag(StaleConditions.Updating) || stale.StaleWithin(DateTime.UtcNow, stale.StaleWhileRevalidate));
        if (updating)
        {
            if (!await cache.Zone.TryLockAsync(key, TimeSpan.Zero, token))
            {
                return await ServeAsync(ctx, proxy, cache, key, stale, "UPDATING");
            }

            if (cache.BackgroundUpdate)
            {
                DetachedProxyRequest detached = DetachedProxyRequest.Create(ctx, proxy, Validators(cache, stale));
                if (ctx.Config.Background.TryStart(t => RefreshInBackgroundAsync(detached, proxy, cache, key, stale, t)))
                {
                    return await ServeAsync(ctx, proxy, cache, key, stale, "UPDATING");
                }

                await detached.DisposeAsync();
            }

            try
            {
                return await RefreshAsync(ctx, proxy, cache, key, stale);
            }
            finally
            {
                cache.Zone.Unlock(key);
            }
        }

        if (cache.CacheLock)
        {
            if (await cache.Zone.TryLockAsync(key, cache.LockTimeout, token))
            {
                try
                {
                    return cache.Zone.Get(key) is { } fresh
                        ? await ServeAsync(ctx, proxy, cache, key, fresh, "HIT")
                        : await RefreshAsync(ctx, proxy, cache, key, stale);
                }
                finally
                {
                    cache.Zone.Unlock(key);
                }
            }

            token.ThrowIfCancellationRequested();
        }

        return await RefreshAsync(ctx, proxy, cache, key, stale);
    }

    /// <summary>Fetches a replacement for an expired entry, revalidating it or falling back to it when configured.</summary>
    private static async Task<PhaseResult> RefreshAsync(RequestContext ctx, ProxySettings proxy, ProxyCacheSettings cache, string key, CachedResponse stale)
    {
        KeyValuePair<string, string>[] validators = Validators(cache, stale);
        bool fallback = !stale.MustRevalidate && ((cache.UseStale & ErrorConditions) != 0 || stale.StaleIfError > TimeSpan.Zero);
        if (validators.Length == 0 && !fallback)
        {
            ctx.SetVariable(Status, "EXPIRED");
            return await CaptureAsync(ctx, proxy, cache, key);
        }

        await using DetachedProxyRequest detached = DetachedProxyRequest.Create(ctx, proxy, validators);
        PhaseResult result = await detached.ExecuteAsync(proxy, ctx.Http.RequestAborted);
        ctx.CopyUpstreamFrom(detached.Context);
        if (validators.Length > 0 && result is Handled && detached.StatusCode == StatusCodes.Status304NotModified)
        {
            CachedResponse current = await RevalidateAsync(cache, key, stale, detached.Context) ?? stale;
            return await ServeAsync(ctx, proxy, cache, key, current, "REVALIDATED");
        }

        if (fallback && CanUseStale(cache, stale, result, detached.StatusCode))
        {
            ctx.Config.ErrorLog.Log(DiagnosticLevel.Info, "serving stale cached response", ctx);
            return await ServeAsync(ctx, proxy, cache, key, stale, "STALE");
        }

        ctx.SetVariable(Status, "EXPIRED");
        return await DeliverAsync(ctx, cache, key, detached, result);
    }

    private static async Task RefreshInBackgroundAsync(DetachedProxyRequest detached, ProxySettings proxy, ProxyCacheSettings cache, string key, CachedResponse stale, CancellationToken token)
    {
        try
        {
            PhaseResult result = await detached.ExecuteAsync(proxy, token);
            if (result is not Handled)
            {
                return;
            }

            if (detached.StatusCode == StatusCodes.Status304NotModified)
            {
                _ = await RevalidateAsync(cache, key, stale, detached.Context);
                return;
            }

            using var capture = new CaptureStream(Stream.Null, detached.Context, cache, key);
            await detached.Body.DrainBufferAsync(capture, token);
            if (await capture.CompleteAsync() is { } response)
            {
                cache.Zone.Store(key, response);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or BadHttpRequestException or UnauthorizedAccessException)
        {
            detached.Context.Config.ErrorLog.Log(DiagnosticLevel.Warn, $"background cache update failed ({ex.GetType().Name})");
        }
        finally
        {
            cache.Zone.Unlock(key);
            await detached.DisposeAsync();
        }
    }

    private static KeyValuePair<string, string>[] Validators(ProxyCacheSettings cache, CachedResponse stale)
    {
        if (!cache.Revalidate)
        {
            return [];
        }

        List<KeyValuePair<string, string>> headers = [];
        if (stale.Header("ETag") is { } etag)
        {
            headers.Add(new("If-None-Match", etag));
        }

        if (stale.Header("Last-Modified") is { } modified)
        {
            headers.Add(new("If-Modified-Since", modified));
        }

        return [.. headers];
    }

    private static bool CanUseStale(ProxyCacheSettings cache, CachedResponse stale, PhaseResult result, int status)
    {
        StaleConditions condition = result switch
        {
            Finish { StatusCode: StatusCodes.Status504GatewayTimeout } => StaleConditions.Timeout,
            Finish { StatusCode: StatusCodes.Status502BadGateway } => StaleConditions.Error | StaleConditions.InvalidHeader,
            Handled => status switch
            {
                500 => StaleConditions.Http500,
                502 => StaleConditions.Http502,
                503 => StaleConditions.Http503,
                504 => StaleConditions.Http504,
                403 => StaleConditions.Http403,
                404 => StaleConditions.Http404,
                429 => StaleConditions.Http429,
                _ => StaleConditions.None,
            },
            _ => StaleConditions.None,
        };
        if (condition == StaleConditions.None)
        {
            return false;
        }

        if ((cache.UseStale & condition) != 0)
        {
            return true;
        }

        // stale-if-error covers network errors and 500, 502, 503 and 504 (RFC 5861).
        bool error = (condition & (StaleConditions.Timeout | StaleConditions.Error | StaleConditions.Http500 | StaleConditions.Http502 |
            StaleConditions.Http503 | StaleConditions.Http504)) != 0;
        return error && stale.StaleIfError > TimeSpan.Zero && stale.StaleWithin(DateTime.UtcNow, stale.StaleIfError);
    }

    /// <summary>Applies a 304 to the stored entry: new freshness and the 304's headers, the same body.</summary>
    private static async Task<CachedResponse?> RevalidateAsync(ProxyCacheSettings cache, string key, CachedResponse stale, RequestContext detached)
    {
        if (detached.UpstreamResponse is not { } upstream)
        {
            return null;
        }

        Freshness freshness = Evaluate(upstream, cache.Valid);
        if (freshness.Ttl <= TimeSpan.Zero)
        {
            return null;
        }

        List<KeyValuePair<string, StringValues>> headers = [.. stale.Headers];
        foreach ((string name, StringValues values) in detached.Response.Headers)
        {
            if (BodyHeaders.Contains(name))
            {
                continue;
            }

            int index = headers.FindIndex(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                headers[index] = new(headers[index].Key, values);
            }
            else
            {
                headers.Add(new(name, values));
            }
        }

        CachedResponse refreshed = stale with
        {
            Headers = [.. headers],
            Created = DateTime.UtcNow,
            Lifetime = freshness.Ttl,
            StaleWhileRevalidate = freshness.StaleWhileRevalidate,
            StaleIfError = freshness.StaleIfError,
            MustRevalidate = freshness.MustRevalidate,
            Size = ProxyCacheZone.EntrySize(stale.BodyLength, headers),
        };
        if (stale.File is not { } file)
        {
            cache.Zone.Store(key, refreshed);
            return refreshed;
        }

        // Disk entries are immutable: write the new header and the existing body to a new file.
        string? temp = null;
        try
        {
            byte[] header = ProxyCacheZone.EncodeHeader(key, refreshed);
            await using (FileStream output = cache.Zone.CreateTempFile())
            {
                temp = output.Name;
                await output.WriteAsync(header);
                await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous);
                input.Position = stale.BodyOffset;
                await CopyRangeAsync(input, output, stale.BodyLength, CancellationToken.None);
            }

            refreshed = refreshed with { File = temp, BodyOffset = header.Length, Size = ProxyCacheZone.EntrySize(header.Length + stale.BodyLength, headers) };
            cache.Zone.Store(key, refreshed);
            return cache.Zone.Lookup(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (temp is not null)
            {
                File.Delete(temp);
            }

            return stale with { Headers = refreshed.Headers };
        }
    }

    /// <summary>Sends a detached response to the client and admits it to the cache when cacheable.</summary>
    private static async Task<PhaseResult> DeliverAsync(RequestContext ctx, ProxyCacheSettings cache, string key, DetachedProxyRequest detached, PhaseResult result)
    {
        if (result is not Handled)
        {
            ctx.Method = detached.Context.Method;
            return result;
        }

        ctx.Status = ctx.Response.StatusCode = detached.StatusCode;
        foreach ((string name, StringValues values) in detached.Context.Response.Headers)
        {
            ctx.Response.Headers[name] = values;
        }

        using var capture = new CaptureStream(ctx.Response.Body, detached.Context, cache, key);
        await detached.Body.DrainBufferAsync(capture, ctx.Http.RequestAborted);
        if (!ctx.Aborted && await capture.CompleteAsync() is { } response)
        {
            cache.Zone.Store(key, response);
        }

        return Handled.Instance;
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

    /// <summary>Replays a cached entry, or answers a miss when its body file is gone.</summary>
    private static async Task<PhaseResult> ServeAsync(RequestContext ctx, ProxySettings proxy, ProxyCacheSettings cache, string key, CachedResponse entry, string status)
    {
        FileStream? file = null;
        if (entry.File is { } path)
        {
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous);
                file.Position = entry.BodyOffset;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cache.Zone.Remove(key, entry);
                ctx.SetVariable(Status, "MISS");
                return await CaptureAsync(ctx, proxy, cache, key);
            }
        }

        await using (file)
        {
            ctx.SetVariable(Status, status);
            ctx.Status = ctx.Response.StatusCode = 200;
            foreach (KeyValuePair<string, StringValues> header in entry.Headers)
            {
                ctx.Response.Headers[header.Key] = header.Value;
            }

            ctx.Response.Headers.Age = ((long)Math.Max(0, (DateTime.UtcNow - entry.Created).TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            if (file is null)
            {
                await ctx.Response.Body.WriteAsync(entry.Body, ctx.Http.RequestAborted);
            }
            else
            {
                await CopyRangeAsync(file, ctx.Response.Body, entry.BodyLength, ctx.Http.RequestAborted);
            }
        }

        return Handled.Instance;
    }

    private static async Task CopyRangeAsync(Stream source, Stream destination, long length, CancellationToken token)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (length > 0)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), token);
                if (read == 0)
                {
                    throw new IOException("cached body file is truncated");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), token);
                length -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<PhaseResult> CaptureAsync(RequestContext ctx, ProxySettings proxy, ProxyCacheSettings cache, string key)
    {
        Stream original = ctx.Response.Body;
        using var stream = new CaptureStream(original, ctx, cache, key);
        ctx.Response.Body = stream;
        try
        {
            PhaseResult result = await ProxyHandler.HandleAsync(ctx, proxy);
            if (result is Handled && !ctx.Aborted && ctx.Status == 200 && await stream.CompleteAsync() is { } response)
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

    internal readonly record struct Freshness(TimeSpan Ttl, TimeSpan StaleWhileRevalidate, TimeSpan StaleIfError, bool MustRevalidate);

    internal static Freshness Evaluate(HttpResponseMessage upstream, TimeSpan valid)
    {
        HttpResponseHeaders headers = upstream.Headers;
        if (headers.Contains("Set-Cookie") || headers.Contains("Vary") || headers.Contains("Pragma") || headers.Contains("Age") ||
            headers.Contains("X-Accel-Expires") || headers.Contains("X-Accel-Buffering") || headers.Contains("WWW-Authenticate") || headers.Contains("Trailer") ||
            upstream.Content.Headers.Contains("Expires") || upstream.Content.Headers.Contains("Content-Range") ||
            upstream.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            return default;
        }

        if (!headers.NonValidated.TryGetValues("Cache-Control", out HeaderStringValues values))
        {
            return new Freshness(valid, default, default, false);
        }

        if (!CacheControlHeaderValue.TryParse(values.ToString(), out CacheControlHeaderValue? control) || control.NoStore || control.Private || control.NoCache ||
            control.MaxAge == TimeSpan.Zero || control.SharedMaxAge == TimeSpan.Zero)
        {
            return default;
        }

        TimeSpan swr = default, sie = default;
        foreach (NameValueHeaderValue extension in control.Extensions)
        {
            switch (extension.Name.ToLowerInvariant())
            {
                case "stale-while-revalidate" when Seconds(extension.Value) is { } s:
                    swr = s;
                    break;
                case "stale-if-error" when Seconds(extension.Value) is { } s:
                    sie = s;
                    break;
                case "immutable" when extension.Value is null:
                    break;
                default:
                    // Unknown directives may restrict sharing; do not cache.
                    return default;
            }
        }

        TimeSpan ttl = valid;
        if ((control.SharedMaxAge ?? control.MaxAge) is { } age)
        {
            TimeSpan elapsed = DateTimeOffset.UtcNow - (headers.Date ?? DateTimeOffset.UtcNow);
            TimeSpan remaining = age - (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);
            ttl = valid == default || remaining < valid ? remaining : valid;
        }

        return new Freshness(ttl, swr, sie, control.MustRevalidate || control.ProxyRevalidate);
    }

    private static TimeSpan? Seconds(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds <= 365L * 24 * 3600
            ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>
    /// Copies a response through while keeping a cacheable copy (memory, or a temporary file of a disk zone). The decision
    /// is taken at the first write, before gzip and per-request OnStarting filters change the response.
    /// </summary>
    private sealed class CaptureStream(Stream inner, RequestContext ctx, ProxyCacheSettings cache, string key) : Stream
    {
        private CachedResponse? _response;
        private FileStream? _file;
        private long _written;
        private bool _failed;
        private bool _started;
        private bool _handedOff;

        /// <summary>The captured entry once every byte arrived; a disk entry's temporary file is closed and handed over.</summary>
        public async ValueTask<CachedResponse?> CompleteAsync()
        {
            if (_response is not { } entry || _failed || _written != entry.BodyLength)
            {
                return null;
            }

            if (_file is { } file)
            {
                try
                {
                    await file.FlushAsync();
                }
                catch (IOException)
                {
                    return null;
                }

                await file.DisposeAsync();
                _file = null;
            }

            _handedOff = true;
            return entry;
        }

        private async ValueTask StartAsync()
        {
            if (ctx.Status != 200 || ctx.UpstreamResponse is not { StatusCode: System.Net.HttpStatusCode.OK } upstream ||
                ctx.Response.ContentLength is not { } length || length <= 0 || length > cache.Zone.MaxEntrySize || Matches(ctx, cache.NoCache))
            {
                return;
            }

            Freshness freshness = Evaluate(upstream, cache.Valid);
            if (freshness.Ttl <= TimeSpan.Zero)
            {
                return;
            }

            KeyValuePair<string, StringValues>[] headers = [.. ctx.Response.Headers];
            var entry = new CachedResponse(headers, DateTime.UtcNow, freshness.Ttl, ProxyCacheZone.EntrySize(length, headers))
            {
                BodyLength = length,
                StaleWhileRevalidate = freshness.StaleWhileRevalidate,
                StaleIfError = freshness.StaleIfError,
                MustRevalidate = freshness.MustRevalidate,
            };
            if (!cache.Zone.Reserve(entry.Size))
            {
                return;
            }

            if (cache.Zone.Path is null)
            {
                _response = entry with { Body = new byte[length] };
                return;
            }

            try
            {
                _file = cache.Zone.CreateTempFile();
                byte[] header = ProxyCacheZone.EncodeHeader(key, entry);
                await _file.WriteAsync(header);
                _response = entry with { File = _file.Name, BodyOffset = header.Length };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cache.Zone.Release(entry.Size);
                await DiscardFileAsync();
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                await StartAsync();
            }

            if (_response is { } entry && !_failed)
            {
                if (buffer.Length > entry.BodyLength - _written)
                {
                    _failed = true;
                }
                else if (_file is not null)
                {
                    try
                    {
                        await _file.WriteAsync(buffer, cancellationToken);
                    }
                    catch (IOException)
                    {
                        _failed = true;
                    }
                }
                else
                {
                    buffer.CopyTo(entry.Body.AsMemory((int)_written));
                }

                _written += buffer.Length;
            }

            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private async ValueTask DiscardFileAsync()
        {
            if (_file is { } file)
            {
                _file = null;
                string name = file.Name;
                await file.DisposeAsync();
                try
                {
                    File.Delete(name);
                }
                catch (IOException)
                {
                    // The cache loader removes leftovers from the temporary directory.
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _response is { } entry)
            {
                cache.Zone.Release(entry.Size);
                _response = null;
                if (!_handedOff)
                {
                    DiscardFileAsync().AsTask().GetAwaiter().GetResult();
                }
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
