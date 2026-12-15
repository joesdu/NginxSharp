using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Variables;

/// <summary>Returns the value of a variable for the current request, or <see langword="null"/> when it is not set.</summary>
public delegate string? VariableGetter(RequestContext ctx);

/// <summary>Resolves variable names to getters at configuration load time.</summary>
public sealed class VariableRegistry
{
    public const string NginxVersion = "1.27.3";

    private static readonly FrozenDictionary<string, VariableGetter> Builtins = CreateBuiltins();

    private static readonly (string Prefix, Func<string, VariableGetter> Factory)[] Prefixes =
    [
        ("http_", name => ctx => ctx.Header(name.Replace('_', '-'))),
        ("sent_http_", name => ctx => SentHeader(ctx, name.Replace('_', '-'))),
        ("upstream_http_", name => ctx => UpstreamHeader(ctx, name.Replace('_', '-'))),
        ("cookie_", name => ctx => ctx.Request.Cookies.TryGetValue(name, out string? v) ? v : null),
        ("arg_", name => ctx => QueryArg(ctx.Args, name)),
    ];

    private readonly Dictionary<string, MapDefinition> _maps = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, GeoDefinition> _geos = [with(StringComparer.Ordinal)];

    internal void AddGeo(string name, GeoDefinition geo) => _geos[name] = geo;

    public static bool IsBuiltin(string name) => Builtins.ContainsKey(name);

    /// <summary>Resolves only request metadata and headers for the safe SSI echo subset.</summary>
    public static bool TryGetSafe(string name, RequestContext ctx, out string? value)
    {
        if (IsSafeBuiltin(name) && Builtins.TryGetValue(name, out VariableGetter? builtin))
        {
            value = builtin(ctx);
            return true;
        }

        foreach ((string prefix, Func<string, VariableGetter> factory) in Prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length)
            {
                value = factory(name[prefix.Length..])(ctx);
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool IsSafeBuiltin(string name) => name switch
    {
        "uri" or "document_uri" or "request_uri" or "args" or "query_string" or "is_args" or
        "request_method" or "request" or "server_protocol" or "scheme" or "https" or "host" or
        "hostname" or "remote_addr" or "realip_remote_addr" or "realip_remote_port" or
        "proxy_protocol_addr" or "proxy_protocol_port" or "remote_port" or "remote_user" or
        "server_addr" or "server_port" or "server_name" or "content_type" or "content_length" or
        "status" or "request_time" or "msec" or "time_local" or "time_iso8601" or "connection" or
        "connection_requests" or "pipe" or "request_id" or "nginx_version" or "upstream_addr" or
        "upstream_status" or "upstream_response_time" or "upstream_connect_time" or "upstream_header_time" => true,
        _ => false,
    };

    public void AddMap(MapDefinition map) => _maps[map.Variable] = map;

    public bool IsMap(string name) => _maps.ContainsKey(name);

    public VariableGetter Resolve(string name)
    {
        if (name.Length == 1 && char.IsAsciiDigit(name[0]))
        {
            int index = name[0] - '0';
            return ctx => ctx.Captures is { } c && index < c.Length ? c[index] : null;
        }

        if (_geos.TryGetValue(name, out GeoDefinition? geo))
        {
            return GuardLookup(geo.Evaluate);
        }

        if (_maps.TryGetValue(name, out MapDefinition? map))
        {
            return GuardLookup(map.Evaluate);
        }

        if (Builtins.TryGetValue(name, out VariableGetter? getter))
        {
            return getter;
        }

        foreach ((string? prefix, Func<string, VariableGetter>? factory) in Prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length)
            {
                VariableGetter inner = factory(name[prefix.Length..]);
                return ctx => ctx.GetVariable(name) ?? inner(ctx);
            }
        }

        return ctx => ctx.GetVariable(name);
    }

    private static VariableGetter GuardLookup(VariableGetter lookup)
    {
        return ctx =>
    {
        if (ctx.LookupDepth >= 64)
        {
            return null;
        }

        ctx.LookupDepth++;
        try
        {
            return lookup(ctx);
        }
        finally
        {
            ctx.LookupDepth--;
        }
    };
    }

    public static string? QueryArg(string? args, string name)
    {
        if (string.IsNullOrEmpty(args))
        {
            return null;
        }

        foreach (string pair in args.Split('&'))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            string key = eq < 0 ? pair : pair[..eq];
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return eq < 0 ? "" : pair[(eq + 1)..];
            }
        }

        return null;
    }

    private static string? SentHeader(RequestContext ctx, string name)
    {
        StringValues v = ctx.Response.Headers[name];
        return v.Count == 0 ? null : v.ToString();
    }

    private static string? UpstreamHeader(RequestContext ctx, string name)
    {
        HttpResponseMessage? response = ctx.UpstreamResponse;
        if (response is null)
        {
            return null;
        }

        if (response.Headers.TryGetValues(name, out IEnumerable<string>? values) || response.Content.Headers.TryGetValues(name, out values))
        {
            return string.Join(", ", values);
        }

        return null;
    }

    private static string Msec(DateTimeOffset t) => (t.ToUnixTimeMilliseconds() / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

    private static string TimeLocal(DateTimeOffset t) => t.ToString("dd/MMM/yyyy:HH:mm:ss ", CultureInfo.InvariantCulture) + t.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "", StringComparison.Ordinal);

    private static string Port(int port) => port == 0 ? "" : port.ToString(CultureInfo.InvariantCulture);

    private static FrozenDictionary<string, VariableGetter> CreateBuiltins()
    {
        var d = new Dictionary<string, VariableGetter>(StringComparer.Ordinal)
        {
            ["uri"] = ctx => ctx.Uri,
            ["document_uri"] = ctx => ctx.Uri,
            ["request_uri"] = ctx => ctx.RequestUri,
            ["args"] = ctx => ctx.Args ?? "",
            ["query_string"] = ctx => ctx.Args ?? "",
            ["is_args"] = ctx => string.IsNullOrEmpty(ctx.Args) ? "" : "?",
            ["request_method"] = ctx => ctx.Request.Method,
            ["request"] = ctx => $"{ctx.Request.Method} {ctx.RequestUri} {ctx.Request.Protocol}",
            ["server_protocol"] = ctx => ctx.Request.Protocol,
            ["scheme"] = ctx => ctx.Request.IsHttps ? "https" : "http",
            ["https"] = ctx => ctx.Request.IsHttps ? "on" : "",
            ["host"] = ctx => ctx.RequestHost ?? ctx.Server?.PrimaryName ?? "",
            ["hostname"] = _ => Environment.MachineName.ToLowerInvariant(),
            ["limit_req_status"] = ctx => ctx.LimitReqStatus,
            ["limit_conn_status"] = ctx => ctx.LimitConnStatus,
            ["remote_addr"] = ctx => ctx.RemoteAddress.ToString(),
            ["realip_remote_addr"] = ctx => ctx.OriginalRemoteAddress.ToString(),
            ["realip_remote_port"] = ctx => Port(ctx.OriginalRemotePort),
            ["proxy_protocol_addr"] = ctx => ctx.ProxySource?.Address.ToString(),
            ["proxy_protocol_port"] = ctx => ctx.ProxySource is { } source ? Port(source.Port) : null,
            ["binary_remote_addr"] = ctx => string.Concat(ctx.RemoteAddress.GetAddressBytes().Select(b => (char)b)),
            ["remote_port"] = ctx => Port(ctx.RemotePort),
            ["remote_user"] = ctx => ctx.RemoteUser,
            ["server_addr"] = ctx => ctx.LocalAddress.ToString(),
            ["server_port"] = ctx => ctx.Http.Connection.LocalPort.ToString(CultureInfo.InvariantCulture),
            ["server_name"] = ctx => ctx.Server?.PrimaryName ?? "",
            ["content_type"] = ctx => ctx.Request.ContentType,
            ["content_length"] = ctx => ctx.Request.Headers.ContentLength?.ToString(CultureInfo.InvariantCulture),
            ["status"] = ctx => ctx.Status.ToString("000", CultureInfo.InvariantCulture),
            ["body_bytes_sent"] = ctx => (ctx.Body?.BytesWritten ?? 0).ToString(CultureInfo.InvariantCulture),
            ["bytes_sent"] = ctx => ((ctx.Body?.BytesWritten ?? 0) + EstimateHeaderSize(ctx.Response)).ToString(CultureInfo.InvariantCulture),
            ["request_length"] = ctx => (EstimateRequestSize(ctx)).ToString(CultureInfo.InvariantCulture),
            ["request_time"] = ctx => ctx.ElapsedSeconds.ToString("F3", CultureInfo.InvariantCulture),
            ["msec"] = _ => Msec(DateTimeOffset.UtcNow),
            ["time_local"] = ctx => TimeLocal(ctx.StartTime),
            ["time_iso8601"] = ctx => ctx.StartTime.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            ["connection"] = ctx => ConnectionNumber(ctx).ToString(CultureInfo.InvariantCulture),
            ["connection_requests"] = ctx => "1",
            ["pipe"] = _ => ".",
            ["request_id"] = ctx => ctx.GetVariable("\0request_id") ?? NewRequestId(ctx),
            ["nginx_version"] = _ => NginxVersion,
            ["pid"] = _ => Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            ["document_root"] = ctx => ctx.DocumentRoot ?? Modules.StaticFiles.StaticFileHandler.DocumentRoot(ctx),
            ["realpath_root"] = ctx => ctx.DocumentRoot ?? Modules.StaticFiles.StaticFileHandler.DocumentRoot(ctx),
            ["request_filename"] = ctx => ctx.RequestFilename ?? Modules.StaticFiles.StaticFileHandler.MapPath(ctx, ctx.Uri),
            ["fastcgi_script_name"] = ctx => ctx.Uri,
            ["fastcgi_path_info"] = _ => "",
            ["proxy_host"] = ctx => ctx.ProxyHost,
            ["proxy_port"] = ctx => ctx.ProxyPort,
            ["proxy_add_x_forwarded_for"] = ctx => ctx.Header("X-Forwarded-For") is { Length: > 0 } xff ? $"{xff}, {ctx.RemoteAddress}" : ctx.RemoteAddress.ToString(),
            ["upstream_addr"] = ctx => ctx.UpstreamAddr,
            ["upstream_status"] = ctx => ctx.UpstreamStatus,
            ["upstream_response_time"] = ctx => ctx.UpstreamResponseTime,
            ["upstream_connect_time"] = ctx => ctx.UpstreamConnectTime,
            ["upstream_header_time"] = ctx => ctx.UpstreamHeaderTime,
            ["limit_rate"] = ctx => (ctx.Location?.LimitRate ?? 0).ToString(CultureInfo.InvariantCulture),
            ["gzip_ratio"] = ctx => ctx.Body is { Compressed: true, UncompressedBytes: > 0 } b ? (b.UncompressedBytes / (double)Math.Max(1, b.BytesWritten)).ToString("F2", CultureInfo.InvariantCulture) : "",
            ["http2"] = ctx => ctx.Request.Protocol == "HTTP/2" ? (ctx.Request.IsHttps ? "h2" : "h2c") : "",
            ["ssl_protocol"] = ctx => ctx.Http.Features.Get<ITlsHandshakeFeature>()?.Protocol switch
            {
                null => null,
                System.Security.Authentication.SslProtocols.Tls13 => "TLSv1.3",
                System.Security.Authentication.SslProtocols.Tls12 => "TLSv1.2",
                var p => p.ToString(),
            },
            ["ssl_cipher"] = ctx => ctx.Http.Features.Get<ITlsHandshakeFeature>()?.NegotiatedCipherSuite?.ToString(),
            ["ssl_server_name"] = ctx => ctx.Http.Features.Get<ITlsHandshakeFeature>()?.HostName,
            ["ssl_session_reused"] = ctx => ctx.Request.IsHttps ? "." : "",
            ["request_body"] = _ => null,
            ["tcpinfo_rtt"] = _ => null,
        };
        return d.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string NewRequestId(RequestContext ctx)
    {
        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        ctx.SetVariable("\0request_id", id);
        return id;
    }

    private static long ConnectionNumber(RequestContext ctx)
    {
        string id = ctx.Http.Features.Get<IHttpConnectionFeature>()?.ConnectionId ?? ctx.Http.Connection.Id;
        return (uint)StringComparer.Ordinal.GetHashCode(id);
    }

    private static long EstimateHeaderSize(HttpResponse response)
    {
        long size = 17;
        foreach ((string? key, StringValues value) in response.Headers)
        {
            size += key.Length + 4 + value.ToString().Length;
        }

        return size;
    }

    private static long EstimateRequestSize(RequestContext ctx)
    {
        long size = ctx.Request.Method.Length + ctx.RequestUri.Length + ctx.Request.Protocol.Length + 4;
        foreach ((string? key, StringValues value) in ctx.Request.Headers)
        {
            size += key.Length + 4 + value.ToString().Length;
        }

        return size + 2 + (ctx.Request.ContentLength ?? 0);
    }
}
