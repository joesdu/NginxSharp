using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using NginxSharp.Server.Model;
using NginxSharp.Server.Modules;

namespace NginxSharp.Server.Pipeline;

/// <summary>Per-request state shared by all phases (the equivalent of <c>ngx_http_request_t</c>).</summary>
public sealed class RequestContext
{
    private static long s_requestCounter;

    public RequestContext(HttpContext http, RuntimeConfig config)
    {
        Http = http;
        Config = config;
        StartTimestamp = Stopwatch.GetTimestamp();
        StartTime = DateTimeOffset.Now;
        RequestNumber = Interlocked.Increment(ref s_requestCounter);
        string? raw = http.Features.Get<IHttpRequestFeature>()?.RawTarget;
        RequestUri = string.IsNullOrEmpty(raw) ? http.Request.Path.ToUriComponent() + http.Request.QueryString.ToUriComponent() : raw;
        int q = RequestUri.IndexOf('?', StringComparison.Ordinal);
        Args = q >= 0 ? RequestUri[(q + 1)..] : null;
        Uri = UriNormalizer.Normalize(q >= 0 ? RequestUri[..q] : RequestUri, mergeSlashes: true) ?? "";
        UriValid = Uri.Length > 0;
        OriginalRemoteAddress = RemoteAddress = Normalize(http.Connection.RemoteIpAddress) ?? IPAddress.Loopback;
        OriginalRemotePort = RemotePort = http.Connection.RemotePort;
        ProxySource = Hosting.ProxyProtocol.GetSource(http);
        LocalAddress = Normalize(http.Connection.LocalIpAddress) ?? IPAddress.Loopback;
    }

    public HttpContext Http { get; }

    public RuntimeConfig Config { get; }

    public HttpRequest Request => Http.Request;

    public HttpResponse Response => Http.Response;

    public ServerConfig Server { get; set; } = null!;

    public LocationConfig Location { get; set; } = null!;

    /// <summary>Current normalized, decoded URI (<c>$uri</c>); changed by rewrite and internal redirects.</summary>
    public string Uri { get; set; }

    public bool UriValid { get; }

    /// <summary>Query string without the leading <c>?</c> (<c>$args</c>).</summary>
    public string? Args { get; set; }

    /// <summary>Original request target (<c>$request_uri</c>).</summary>
    public string RequestUri { get; }

    public string Method { get; set; } = "";

    public IPAddress OriginalRemoteAddress { get; }

    public int OriginalRemotePort { get; }

    public IPEndPoint? ProxySource { get; }

    public IPAddress RemoteAddress { get; internal set; }

    public int RemotePort { get; internal set; }

    internal int LookupDepth { get; set; }

    public IPAddress LocalAddress { get; }

    public long StartTimestamp { get; }

    public DateTimeOffset StartTime { get; }

    public long RequestNumber { get; }

    public int Status { get; set; }

    internal string? LimitReqStatus { get; set; }

    internal string? LimitConnStatus { get; set; }

    internal ConnectionLease? ConnectionLease { get; set; }

    /// <summary>Status forced by <c>error_page</c> for the response produced after the internal redirect.</summary>
    public int? OverrideStatus { get; set; }

    public bool IsInternal { get; set; }

    public bool InErrorPage { get; set; }

    public int UriChanges { get; set; }

    /// <summary>The URI was changed by <c>rewrite ... break</c> inside the current location (affects <c>proxy_pass</c> URI replacement).</summary>
    public bool LocationRewritten { get; set; }

    /// <summary>Regex captures of the last successful match (<c>$0..$9</c>).</summary>
    public string?[]? Captures { get; set; }

    public Dictionary<string, string>? Variables { get; private set; }

    public string? RemoteUser { get; set; }

    public string? ProxyHost { get; set; }

    public string? ProxyPort { get; set; }

    public string? UpstreamAddr { get; set; }

    public string? UpstreamStatus { get; set; }

    public string? UpstreamResponseTime { get; set; }

    public string? UpstreamConnectTime { get; set; }

    public string? UpstreamHeaderTime { get; set; }

    public HttpResponseMessage? UpstreamResponse { get; set; }

    public string? RequestFilename { get; set; }

    public string? DocumentRoot { get; set; }

    public ResponseBodyStream? Body { get; set; }

    public bool ResponseStarted => Http.Response.HasStarted;

    public bool Aborted => Http.RequestAborted.IsCancellationRequested;

    public double ElapsedSeconds => Stopwatch.GetElapsedTime(StartTimestamp).TotalSeconds;

    /// <summary>Copies routing, rewrite and variable state into a detached request that replays this one.</summary>
    internal void CopyStateFrom(RequestContext source)
    {
        Server = source.Server;
        Location = source.Location;
        Uri = source.Uri;
        Args = source.Args;
        Method = source.Method;
        RemoteAddress = source.RemoteAddress;
        RemotePort = source.RemotePort;
        IsInternal = source.IsInternal;
        UriChanges = source.UriChanges;
        LocationRewritten = source.LocationRewritten;
        Captures = source.Captures;
        RemoteUser = source.RemoteUser;
        RequestFilename = source.RequestFilename;
        DocumentRoot = source.DocumentRoot;
        Variables = source.Variables is null ? null : new Dictionary<string, string>(source.Variables, StringComparer.Ordinal);
    }

    /// <summary>Copies the <c>$upstream_*</c> results of a detached request back for logging.</summary>
    internal void CopyUpstreamFrom(RequestContext detached)
    {
        ProxyHost = detached.ProxyHost;
        ProxyPort = detached.ProxyPort;
        UpstreamAddr = detached.UpstreamAddr;
        UpstreamStatus = detached.UpstreamStatus;
        UpstreamResponseTime = detached.UpstreamResponseTime;
        UpstreamConnectTime = detached.UpstreamConnectTime;
        UpstreamHeaderTime = detached.UpstreamHeaderTime;
        UpstreamResponse = detached.UpstreamResponse;
    }

    public string? GetVariable(string name) => Variables?.GetValueOrDefault(name);

    public void SetVariable(string name, string value) => (Variables ??= [with(StringComparer.Ordinal)])[name] = value;

    /// <summary>Stores <c>$0..$9</c> and named captures (as variables) of a successful match.</summary>
    public void SetCaptures(Util.PcreRegex regex, System.Text.RegularExpressions.Match match)
    {
        GroupCollection groups = match.Groups;
        string?[] captures = new string?[Math.Min(groups.Count, 10)];
        for (int i = 0; i < captures.Length; i++)
        {
            captures[i] = groups[i].Success ? groups[i].Value : null;
        }

        Captures = captures;
        for (int i = 1; i < groups.Count && i < regex.GroupNames.Count; i++)
        {
            if (regex.GroupNames[i] is { } name)
            {
                SetVariable(name, groups[i].Success ? groups[i].Value : "");
            }
        }
    }

    public string? Header(string name)
    {
        StringValues v = Http.Request.Headers[name];
        return v.Count == 0 ? null : v.Count == 1 ? v[0] : string.Join(", ", (IEnumerable<string?>)v);
    }

    /// <summary>Host without port, lower-cased (<c>$host</c> without the fallback).</summary>
    public string? RequestHost
    {
        get
        {
            if (field is not null)
            {
                return field.Length == 0 ? null : field;
            }

            string host = Http.Request.Host.Host;
            field = string.IsNullOrEmpty(host) ? "" : host.TrimEnd('.').ToLowerInvariant();
            return field.Length == 0 ? null : field;
        }
    }

    private static IPAddress? Normalize(IPAddress? address) => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}
