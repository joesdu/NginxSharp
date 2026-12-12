using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules.StaticFiles;

/// <summary>The index, autoindex and static modules: maps the URI to a file and serves it.</summary>
public static class StaticFileHandler
{
    private const int BufferSize = 64 * 1024;

    /// <summary><c>$document_root</c>: the evaluated <c>root</c> (or <c>alias</c>) of the current location.</summary>
    public static string DocumentRoot(RequestContext ctx)
    {
        LocationConfig loc = ctx.Location;
        string value = loc.Alias is not null ? loc.Alias.Evaluate(ctx) : loc.Root.Evaluate(ctx);
        string full = ctx.Config.Paths.Resolve(value);
        return full.Length > 1 ? full.TrimEnd('/', '\\') : full;
    }

    /// <summary>Maps a URI to a file system path (<c>ngx_http_map_uri_to_path</c>).</summary>
    public static string MapPath(RequestContext ctx, string uri)
    {
        LocationConfig loc = ctx.Location;
        string path;
        if (loc.Alias is not null)
        {
            string alias = loc.Alias.Evaluate(ctx);
            if (loc.HasRegexAlias)
            {
                path = alias;
            }
            else
            {
                string rest = uri.Length >= loc.Pattern.Length && uri.StartsWith(loc.Pattern, StringComparison.OrdinalIgnoreCase)
                    ? uri[loc.Pattern.Length..]
                    : uri;
                path = alias + rest;
            }
        }
        else
        {
            path = loc.Root.Evaluate(ctx).TrimEnd('/') + uri;
        }

        string full = ctx.Config.Paths.Resolve(path);
        if (uri.EndsWith('/') && !full.EndsWith(Path.DirectorySeparatorChar))
        {
            full += Path.DirectorySeparatorChar;
        }

        return full;
    }

    /// <summary>Rejects names that Windows would silently alias (<c>file.txt.</c>, <c>file::$DATA</c>, device names).</summary>
    public static bool IsUnsafePath(string uri)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        foreach (string segment in uri.Split('/'))
        {
            if (segment.Length == 0)
            {
                continue;
            }

            if (segment.Contains(':', StringComparison.Ordinal) || segment.Contains('\\', StringComparison.Ordinal) || segment.EndsWith('.') || segment.EndsWith(' ') || IsShortName(segment))
            {
                return true;
            }

            string stem = segment.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3])))
            {
                return true;
            }
        }

        return false;

        static bool IsShortName(string segment)
        {
            int tilde = segment.IndexOf('~', StringComparison.Ordinal);
            return tilde >= 0 && tilde + 1 < segment.Length && char.IsAsciiDigit(segment[tilde + 1]);
        }
    }

    public static async Task<PhaseResult> HandleAsync(RequestContext ctx)
    {
        string method = ctx.Method;
        if (method is not ("GET" or "HEAD" or "POST"))
        {
            return new Finish(StatusCodes.Status405MethodNotAllowed);
        }

        if (IsUnsafePath(ctx.Uri))
        {
            return new Finish(StatusCodes.Status404NotFound);
        }

        if (ctx.Uri.EndsWith('/'))
        {
            return await HandleDirectoryAsync(ctx);
        }

        string path = MapPath(ctx, ctx.Uri);
        ctx.RequestFilename = path;
        if (Directory.Exists(path))
        {
            ctx.Response.Headers.Location = BuildRedirect(ctx, UriNormalizer.Escape(ctx.Uri) + "/" + (string.IsNullOrEmpty(ctx.Args) ? "" : "?" + ctx.Args));
            return new Finish(StatusCodes.Status301MovedPermanently);
        }

        var file = new FileInfo(path);
        if (!file.Exists)
        {
            if (ctx.Location.LogNotFound)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"open() \"{path}\" failed (2: No such file or directory)", ctx);
            }

            return new Finish(StatusCodes.Status404NotFound);
        }

        if (method == "POST")
        {
            return new Finish(StatusCodes.Status405MethodNotAllowed);
        }

        return await SendFileAsync(ctx, file);
    }

    private static async Task<PhaseResult> HandleDirectoryAsync(RequestContext ctx)
    {
        string dir = MapPath(ctx, ctx.Uri);
        foreach (ComplexValue index in ctx.Location.Index)
        {
            string name = index.Evaluate(ctx);
            if (name.Length == 0)
            {
                continue;
            }

            if (name[0] == '/')
            {
                return new InternalRedirect(name, ctx.Args);
            }

            if (File.Exists(Path.Combine(dir, name)))
            {
                return new InternalRedirect(ctx.Uri + name, ctx.Args);
            }
        }

        if (!Directory.Exists(dir))
        {
            if (ctx.Location.LogNotFound)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"\"{dir}\" is not found (2: No such file or directory)", ctx);
            }

            return new Finish(StatusCodes.Status404NotFound);
        }

        if (ctx.Location.Autoindex)
        {
            if (ctx.Method == "POST")
            {
                return new Finish(StatusCodes.Status405MethodNotAllowed);
            }

            await Autoindex.WriteAsync(ctx, dir);
            return Handled.Instance;
        }

        ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"directory index of \"{dir}\" is forbidden", ctx);
        return new Finish(StatusCodes.Status403Forbidden);
    }

    public static string BuildRedirect(RequestContext ctx, string location)
    {
        if (!location.StartsWith('/') || !ctx.Location.AbsoluteRedirect)
        {
            return location;
        }

        string scheme = ctx.Request.IsHttps ? "https" : "http";
        string host = ctx.Location.ServerNameInRedirect ? ctx.Server.PrimaryName : ctx.RequestHost ?? ctx.Server.PrimaryName;
        if (string.IsNullOrEmpty(host))
        {
            host = ctx.LocalAddress.ToString();
        }

        int port = ctx.Http.Connection.LocalPort;
        bool showPort = ctx.Location.PortInRedirect && port != 0 && !(scheme == "http" && port == 80) && !(scheme == "https" && port == 443);
        return showPort ? $"{scheme}://{host}:{port}{location}" : $"{scheme}://{host}{location}";
    }

    private static async Task<PhaseResult> SendFileAsync(RequestContext ctx, FileInfo file)
    {
        HttpResponse response = ctx.Response;
        HttpRequest request = ctx.Request;
        long length = file.Length;
        DateTime modified = file.LastWriteTimeUtc;
        var modifiedSeconds = new DateTimeOffset(modified.Ticks - (modified.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        int status = ctx.OverrideStatus ?? StatusCodes.Status200OK;
        string etag = $"\"{new DateTimeOffset(modified).ToUnixTimeSeconds():x}-{length:x}\"";

        response.ContentType = ctx.Location.Types.Get(file.Name) ?? ctx.Location.DefaultType;
        if (status == StatusCodes.Status200OK)
        {
            response.Headers.LastModified = modifiedSeconds.ToString("R", CultureInfo.InvariantCulture);
            if (ctx.Location.Etag)
            {
                response.Headers.ETag = etag;
            }

            response.Headers.AcceptRanges = "bytes";
            if (NotModified(ctx, request, etag, modifiedSeconds))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                ctx.Status = StatusCodes.Status304NotModified;
                _ = response.Headers.Remove(HeaderNames.AcceptRanges);
                return Handled.Instance;
            }
        }

        long offset = 0;
        long count = length;
        if (status == StatusCodes.Status200OK && request.Headers.Range.Count > 0 && RangeApplies(request, etag, modifiedSeconds))
        {
            (long Start, long End)? range = ParseRange(request.Headers.Range.ToString(), length);
            if (range is null)
            {
                response.Headers.ContentRange = $"bytes */{length}";
                return new Finish(StatusCodes.Status416RangeNotSatisfiable);
            }

            if (range is var (start, end) && (start != 0 || end != length - 1))
            {
                status = StatusCodes.Status206PartialContent;
                offset = start;
                count = end - start + 1;
                response.Headers.ContentRange = $"bytes {start}-{end}/{length}";
            }
        }

        response.StatusCode = status;
        ctx.Status = status;
        response.ContentLength = count;
        if (ctx.Method == "HEAD" || count == 0)
        {
            return Handled.Instance;
        }

        await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (offset > 0)
        {
            _ = stream.Seek(offset, SeekOrigin.Begin);
        }

        await CopyAsync(stream, response.Body, count, ctx.Http.RequestAborted);
        return Handled.Instance;
    }

    private static bool NotModified(RequestContext ctx, HttpRequest request, string etag, DateTimeOffset modified)
    {
        StringValues inm = request.Headers.IfNoneMatch;
        if (inm.Count > 0)
        {
            string value = inm.ToString();
            return value == "*" || value.Split(',').Any(t => t.Trim().TrimStart('W', '/') == etag);
        }

        StringValues ims = request.Headers.IfModifiedSince;
        if (ims.Count == 0 || ctx.Location.IfModifiedSince == IfModifiedSinceMode.Off ||
            !DateTimeOffset.TryParse(ims.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset since))
        {
            return false;
        }

        return ctx.Location.IfModifiedSince == IfModifiedSinceMode.Exact ? since == modified : modified <= since;
    }

    private static bool RangeApplies(HttpRequest request, string etag, DateTimeOffset modified)
    {
        StringValues ifRange = request.Headers.IfRange;
        if (ifRange.Count == 0)
        {
            return true;
        }

        string value = ifRange.ToString();
        if (value.StartsWith('"') || value.StartsWith("W/", StringComparison.Ordinal))
        {
            return value == etag;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset date) && date == modified;
    }

    /// <summary>Parses a single byte range. Returns <see langword="null"/> if unsatisfiable; the whole file for multi-range requests.</summary>
    public static (long Start, long End)? ParseRange(string header, long length)
    {
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return (0, length - 1);
        }

        string spec = header[6..].Trim();
        if (spec.Contains(',', StringComparison.Ordinal))
        {
            return (0, length - 1);
        }

        int dash = spec.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0)
        {
            return (0, length - 1);
        }

        string first = spec[..dash].Trim();
        string last = spec[(dash + 1)..].Trim();
        if (first.Length == 0)
        {
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out long suffix) || suffix == 0 || length == 0)
            {
                return null;
            }

            return (Math.Max(0, length - suffix), length - 1);
        }

        if (!long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out long start) || start >= length)
        {
            return null;
        }

        long end = length - 1;
        if (last.Length > 0)
        {
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
            {
                return null;
            }

            end = Math.Min(end, length - 1);
        }

        return (start, end);
    }

    private static async Task CopyAsync(Stream source, Stream destination, long count, CancellationToken token)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (count > 0)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), token);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), token);
                count -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
