using System.Diagnostics;
using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules;

/// <summary>
/// Wraps the response body: counts bytes for <c>$body_bytes_sent</c> and applies the gzip filter,
/// deciding on the first write (when the response headers are final).
/// </summary>
public sealed class ResponseBodyStream(Stream inner, RequestContext ctx) : Stream
{
    private bool _decided;
    private bool _filtering;
    private bool _filterDisabled;
    private MemoryStream? _filterBuffer;
    private GZipStream? _gzip;
    private ResponseRateLimiter? _rateLimiter;

    public long BytesWritten { get; private set; }

    public long UncompressedBytes { get; private set; }

    public bool Compressed => _gzip is not null;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (ShouldFilter())
        {
            return;
        }

        Decide();
        if (_gzip is not null)
        {
            await _gzip.FlushAsync(cancellationToken);
        }

        await inner.FlushAsync(cancellationToken);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (ShouldFilter())
        {
            if (_filterBuffer!.Length + buffer.Length > ResponseBodyFilter.MaxInputBytes)
            {
                _filtering = false;
                _filterDisabled = true;
                byte[] pending = _filterBuffer.ToArray();
                _filterBuffer.Dispose();
                _filterBuffer = null;
                await WriteCoreAsync(pending, cancellationToken);
            }
            else
            {
                await _filterBuffer.WriteAsync(buffer, cancellationToken);
                return;
            }
        }

        await WriteCoreAsync(buffer, cancellationToken);
    }

    /// <summary>Finishes body filters and the gzip stream (writes the trailer) at the end of the request.</summary>
    public async Task CompleteAsync()
    {
        if (_filtering)
        {
            byte[] original = _filterBuffer!.ToArray();
            _filterBuffer.Dispose();
            _filterBuffer = null;
            _filtering = false;
            byte[] transformed = ResponseBodyFilter.Transform(ctx, original);
            ctx.Response.ContentLength = null;
            await WriteCoreAsync(transformed, ctx.Http.RequestAborted);
        }

        if (_gzip is not null)
        {
            await _gzip.DisposeAsync();
            _gzip = null;
        }
    }

    private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        Decide();
        UncompressedBytes += buffer.Length;
        if (_gzip is not null)
        {
            await _gzip.WriteAsync(buffer, cancellationToken);
            return;
        }

        await ThrottleAsync(buffer.Length, cancellationToken);
        await inner.WriteAsync(buffer, cancellationToken);
        BytesWritten += buffer.Length;
    }

    private bool ShouldFilter()
    {
        if (_filtering || _filterDisabled || !ResponseBodyFilter.ShouldBuffer(ctx))
        {
            return _filtering;
        }

        _filtering = true;
        _filterBuffer = new MemoryStream();
        ctx.Response.ContentLength = null;
        _ = ctx.Response.Headers.Remove(HeaderNames.AcceptRanges);
        _ = ctx.Response.Headers.Remove(HeaderNames.ETag);
        _ = ctx.Response.Headers.Remove(HeaderNames.LastModified);
        return true;
    }

    private ValueTask ThrottleAsync(int bytes, CancellationToken cancellationToken)
    {
        if (_rateLimiter is null && ctx.Location.LimitRate > 0)
        {
            _rateLimiter = new ResponseRateLimiter(ctx.Location.LimitRate, ctx.Location.LimitRateAfter);
        }

        return _rateLimiter?.WaitAsync(bytes, cancellationToken) ?? ValueTask.CompletedTask;
    }

    private void Decide()
    {
        if (_decided)
        {
            return;
        }

        _decided = true;
        if (ctx.Response.HasStarted || !GzipFilter.ShouldCompress(ctx))
        {
            return;
        }

        IHeaderDictionary headers = ctx.Response.Headers;
        headers.ContentLength = null;
        headers.ContentEncoding = "gzip";
        if (headers.ETag.Count > 0 && headers.ETag.ToString() is { } etag && !etag.StartsWith("W/", StringComparison.Ordinal))
        {
            headers.ETag = "W/" + etag;
        }

        _ = headers.Remove(HeaderNames.AcceptRanges);
        int level = Math.Clamp(ctx.Location.Gzip.Level, 1, 9);
        _gzip = new GZipStream(new CountingStream(inner, this), new ZLibCompressionOptions { CompressionLevel = level }, leaveOpen: true);
    }

    private sealed class CountingStream(Stream inner, ResponseBodyStream owner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await owner.ThrottleAsync(buffer.Length, cancellationToken);
            await inner.WriteAsync(buffer, cancellationToken);
            owner.BytesWritten += buffer.Length;
        }
    }

    private sealed class ResponseRateLimiter(long rate, long after)
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _sent;

        public async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
        {
            if (bytes <= 0)
            {
                return;
            }

            _sent += bytes;
            long billable = Math.Max(0, _sent - after);
            if (billable == 0)
            {
                return;
            }

            long target = _started + (long)(billable * (double)Stopwatch.Frequency / rate);
            while (target > Stopwatch.GetTimestamp())
            {
                double seconds = (target - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(seconds, 1)), cancellationToken);
            }
        }
    }
}

/// <summary>Decision logic of <c>ngx_http_gzip_filter_module</c>.</summary>
public static class GzipFilter
{
    public static bool ShouldCompress(RequestContext ctx)
    {
        GzipSettings gzip = ctx.Location.Gzip;
        HttpResponse response = ctx.Response;
        if (!gzip.Enabled || response.StatusCode is not (200 or 403 or 404) || ctx.Method == "HEAD")
        {
            return false;
        }

        if (response.Headers.ContentEncoding.Count > 0 || (response.ContentLength is { } len && len < gzip.MinLength))
        {
            return false;
        }

        if (!TypeMatches(gzip, response.ContentType))
        {
            return false;
        }

        if (gzip.RequireHttp11 && ctx.Request.Protocol == "HTTP/1.0")
        {
            return false;
        }

        if (gzip.Vary)
        {
            string vary = response.Headers.Vary.ToString();
            if (!vary.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                response.Headers.Append(HeaderNames.Vary, "Accept-Encoding");
            }
        }

        if (ctx.Request.Headers.Via.Count > 0 && !ProxiedAllowed(ctx))
        {
            return false;
        }

        string ua = ctx.Request.Headers.UserAgent.ToString();
        if (gzip.Disable?.IsMatch(ua) == true || (gzip.DisableMsie6 && ua.Contains("MSIE 6.", StringComparison.Ordinal) && !ua.Contains("SV1", StringComparison.Ordinal)))
        {
            return false;
        }

        return AcceptsGzip(ctx.Request.Headers.AcceptEncoding.ToString());
    }

    private static bool TypeMatches(Model.GzipSettings gzip, string? contentType)
    {
        if (gzip.AllTypes)
        {
            return true;
        }

        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        int semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        string media = (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim().ToLowerInvariant();
        return media == "text/html" || gzip.Types.Contains(media);
    }

    private static bool ProxiedAllowed(RequestContext ctx)
    {
        HashSet<string> proxied = ctx.Location.Gzip.Proxied;
        if (proxied.Contains("off"))
        {
            return false;
        }

        if (proxied.Contains("any"))
        {
            return true;
        }

        IHeaderDictionary headers = ctx.Response.Headers;
        string cc = headers.CacheControl.ToString();
        return (proxied.Contains("expired") && headers.Expires.Count > 0)
            || (proxied.Contains("no-cache") && cc.Contains("no-cache", StringComparison.OrdinalIgnoreCase))
            || (proxied.Contains("no-store") && cc.Contains("no-store", StringComparison.OrdinalIgnoreCase))
            || (proxied.Contains("private") && cc.Contains("private", StringComparison.OrdinalIgnoreCase))
            || (proxied.Contains("no_last_modified") && headers.LastModified.Count == 0)
            || (proxied.Contains("no_etag") && headers.ETag.Count == 0)
            || (proxied.Contains("auth") && ctx.Request.Headers.Authorization.Count > 0);
    }

    public static bool AcceptsGzip(string acceptEncoding)
    {
        foreach (string part in acceptEncoding.Split(','))
        {
            string token = part.Trim();
            int semi = token.IndexOf(';', StringComparison.Ordinal);
            string name = (semi >= 0 ? token[..semi] : token).Trim();
            if (!name.Equals("gzip", StringComparison.OrdinalIgnoreCase) && !name.Equals("x-gzip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (semi < 0)
            {
                return true;
            }

            string q = token[(semi + 1)..].Replace(" ", "", StringComparison.Ordinal);
            return !(q.StartsWith("q=0", StringComparison.OrdinalIgnoreCase) && q.TrimEnd('0').TrimEnd('.') is "q=0" or "q=");
        }

        return false;
    }
}
