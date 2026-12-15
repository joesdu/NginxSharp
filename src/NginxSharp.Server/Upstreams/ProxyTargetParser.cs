using System.Collections.Concurrent;
using System.Globalization;
using NginxSharp.Server.Model;

namespace NginxSharp.Server.Upstreams;

/// <summary>Parses <c>proxy_pass</c> URLs and resolves them to upstream groups (named or implicit).</summary>
public sealed class UpstreamResolver(IReadOnlyDictionary<string, UpstreamGroup> named)
{
    private readonly ConcurrentDictionary<string, UpstreamGroup> _implicit = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, UpstreamGroup> Named => named;

    public IEnumerable<UpstreamGroup> All => named.Values.Concat(_implicit.Values);

    /// <summary>Parses a gRPC target, mapping grpc/grpcs transport schemes to HTTP/2 HTTP/HTTPS.</summary>
    public (ProxyTarget? Target, string? Error) ParseGrpc(string url)
    {
        string translated = url.StartsWith("grpc://", StringComparison.OrdinalIgnoreCase)
            ? "http://" + url[7..]
            : url.StartsWith("grpcs://", StringComparison.OrdinalIgnoreCase)
                ? "https://" + url[8..]
                : url;
        return Parse(translated);
    }

    /// <returns>The parsed target, or an error message.</returns>
    public (ProxyTarget? Target, string? Error) Parse(string url)
    {
        string scheme;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "http";
        }
        else if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "https";
        }
        else
        {
            return (null, $"invalid URL prefix in \"{url}\"");
        }

        string rest = url[(scheme.Length + 3)..];
        if (rest.StartsWith("unix:", StringComparison.Ordinal))
        {
            return (null, $"unix domain sockets are not supported in \"{url}\"");
        }

        int slash = rest.IndexOf('/', StringComparison.Ordinal);
        string hostPort = slash < 0 ? rest : rest[..slash];
        string? uri = slash < 0 ? null : rest[slash..];
        if (hostPort.Length == 0)
        {
            return (null, $"no host in \"{url}\"");
        }

        int defaultPort = scheme == "https" ? 443 : 80;
        string host;
        int port;
        bool hasPort = false;
        int bracket = hostPort.LastIndexOf(']');
        int colon = hostPort.LastIndexOf(':');
        if (colon > bracket)
        {
            host = hostPort[..colon];
            if (!int.TryParse(hostPort[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is <= 0 or > 65535)
            {
                return (null, $"invalid port in upstream \"{hostPort}\"");
            }

            hasPort = true;
        }
        else
        {
            host = hostPort;
            port = defaultPort;
        }

        if (!hasPort && named.TryGetValue(host, out UpstreamGroup? group))
        {
            return (new ProxyTarget(scheme, group, uri, host, port.ToString(CultureInfo.InvariantCulture)), null);
        }

        string proxyHost = port == defaultPort ? host : $"{host}:{port}";
        string key = $"{scheme}://{host}:{port}";
        string bareHost = host.Trim('[', ']');
        UpstreamGroup implicitGroup = _implicit.GetOrAdd(key, _ => new UpstreamGroup(proxyHost, [new UpstreamPeer(bareHost, port, 1, 1, TimeSpan.FromSeconds(10), false, false)], BalancerKind.RoundRobin, isImplicit: true));
        return (new ProxyTarget(scheme, implicitGroup, uri, proxyHost, port.ToString(CultureInfo.InvariantCulture)), null);
    }
}
