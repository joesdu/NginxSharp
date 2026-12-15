using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Model;
using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private StreamConfig CompileStream(Directive stream)
    {
        ConfigBlock block = stream.Block!;
        Dictionary<string, UpstreamGroup> upstreams = new(StringComparer.OrdinalIgnoreCase);
        foreach (Directive upstream in block.All("upstream"))
        {
            string name = upstream.Args[0];
            if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                throw ConfigException.InvalidValue(upstream, name);
            }

            if (!upstreams.TryAdd(name, CompileUpstream(upstream, stream: true, resolver: block.Last("resolver"), resolverTimeout: block.Last("resolver_timeout"))))
            {
                throw new ConfigException($"duplicate upstream \"{upstream.Args[0]}\"", upstream);
            }
        }

        var streamScope = new Scope(block, null);
        ValidateTlsOptions(block);
        List<StreamServerConfig> servers = [];
        foreach (Directive server in block.All("server"))
        {
            Scope scope = streamScope.Child(server.Block!);
            ValidateTlsOptions(server.Block!);
            IReadOnlyList<Directive> listens = server.Block!.All("listen").ToList();
            Directive? proxy = server.Block.Last("proxy_pass");
            if (listens.Count == 0)
            {
                throw new ConfigException("no \"listen\" is defined for stream server", server);
            }

            if (proxy is null)
            {
                throw new ConfigException("no \"proxy_pass\" is defined for stream server", server);
            }

            StreamProxyTarget target = ParseStreamTarget(proxy, upstreams);
            List<StreamListenOptions> options = [.. listens.Select(ParseStreamListen)];
            TlsSettings? tls = options.Any(o => o.Ssl)
                ? LoadTls(scope, server) with { Handshake = CompileHandshakePolicy(scope, [], server) }
                : null;
            TimeSpan handshakeTimeout = scope.Get("ssl_handshake_timeout") is { } ht ? NginxValues.ParseTime(ht) : TimeSpan.FromSeconds(60);
            StreamUpstreamTls? upstreamTls = CompileStreamUpstreamTls(scope);
            for (int i = 0; i < options.Count; i++)
            {
                if (servers.Any(existing => Conflicts(existing.Listen, options[i])))
                {
                    throw new ConfigException("duplicate stream listener", listens[i]);
                }

                servers.Add(new StreamServerConfig(options[i], target)
                {
                    Tls = options[i].Ssl ? tls : null,
                    HandshakeTimeout = handshakeTimeout,
                    UpstreamTls = upstreamTls,
                });
            }
        }

        return servers.Count == 0 ? throw new ConfigException("no server is defined in stream", stream) : new StreamConfig { Servers = servers };
    }

    private static bool Conflicts(StreamListenOptions left, StreamListenOptions right) =>
        left.UnixPath is not null || right.UnixPath is not null
            ? left.UnixPath == right.UnixPath
            : left.Protocol == right.Protocol && left.Port == right.Port &&
                (left.IsWildcard || right.IsWildcard || left.Address!.Equals(right.Address));

    private StreamListenOptions ParseStreamListen(Directive directive)
    {
        string value = directive.Args[0];
        string? unix = null;
        IPAddress? address = null;
        int port = 0;
        if (value.StartsWith("unix:", StringComparison.Ordinal))
        {
            unix = ParseUnixPath(directive, value);
        }
        else
        {
            (string host, port) = ParseStreamHostPort(directive, value);
            address = host == "*" ? null : IPAddress.TryParse(host, out IPAddress? parsed) ? parsed : ResolveListenHost(directive, host);
        }

        StreamProtocol protocol = StreamProtocol.Tcp;
        bool ssl = false;
        HashSet<string> seen = [];
        foreach (string arg in directive.Args.Skip(1))
        {
            if (!seen.Add(arg))
            {
                throw ConfigException.InvalidValue(directive, arg);
            }

            switch (arg)
            {
                case "udp" when unix is null:
                    protocol = StreamProtocol.Udp;
                    break;
                case "tcp":
                    break;
                case "ssl":
                    ssl = true;
                    break;
                default:
                    throw ConfigException.InvalidValue(directive, arg);
            }
        }

        if (ssl && protocol == StreamProtocol.Udp)
        {
            throw new ConfigException("\"ssl\" parameter is incompatible with \"udp\"", directive);
        }

        return new StreamListenOptions(address, port, protocol) { UnixPath = unix, Ssl = ssl };
    }

    /// <summary>The <c>proxy_ssl_*</c> settings; <see langword="null"/> without <c>proxy_ssl on</c>.</summary>
    private StreamUpstreamTls? CompileStreamUpstreamTls(Scope scope)
    {
        if (!scope.Flag("proxy_ssl", false))
        {
            return null;
        }

        bool verify = scope.Flag("proxy_ssl_verify", false);
        X509Certificate2[] trusted = scope.Get("proxy_ssl_trusted_certificate") is { } t ? LoadClientAuthorities(t) : [];
        if (verify && trusted.Length == 0)
        {
            throw new ConfigException("no \"proxy_ssl_trusted_certificate\" for \"proxy_ssl_verify\"", scope.Get("proxy_ssl_verify")!);
        }

        int depth = scope.Get("proxy_ssl_verify_depth") is { } d ? NginxValues.ParseInt(d) : 1;
        string? name = scope.Get("proxy_ssl_name") is { } n
            ? n.Args[0].Contains('$') || Uri.CheckHostName(n.Args[0]) == UriHostNameType.Unknown ? throw ConfigException.InvalidValue(n, n.Args[0]) : n.Args[0]
            : null;
        X509Certificate2? client = null;
        Directive? certificate = scope.Get("proxy_ssl_certificate");
        Directive? key = scope.Get("proxy_ssl_certificate_key");
        if (certificate is not null || key is not null)
        {
            if (certificate is null || key is null)
            {
                throw new ConfigException("\"proxy_ssl_certificate\" requires \"proxy_ssl_certificate_key\"", certificate ?? key!);
            }

            client = LoadCertificate(certificate, _paths.ResolveConf(certificate.Args[0]), _paths.ResolveConf(key.Args[0]), []);
        }

        return new StreamUpstreamTls(ParseSslProtocols(scope.Get("proxy_ssl_protocols")), verify, depth, trusted, name, scope.Flag("proxy_ssl_server_name", false))
        {
            ClientCertificate = client,
        };
    }

    private static StreamProxyTarget ParseStreamTarget(Directive directive, IReadOnlyDictionary<string, UpstreamGroup> upstreams)
    {
        string value = directive.Args[0];
        if (value.Contains("$", StringComparison.Ordinal) || value.Contains("://", StringComparison.Ordinal))
        {
            throw new ConfigException("stream proxy_pass requires a fixed host and port or an upstream group", directive);
        }

        if (upstreams.TryGetValue(value, out UpstreamGroup? upstream))
        {
            return new StreamProxyTarget(value, 0) { Upstream = upstream };
        }

        if (value.StartsWith("unix:", StringComparison.Ordinal))
        {
            return new StreamProxyTarget("localhost", 0) { UnixPath = ParseUnixPath(directive, value) };
        }

        (string host, int port) = ParseStreamEndpoint(directive);
        return new StreamProxyTarget(host, port);
    }

    private static (string Host, int Port) ParseStreamEndpoint(Directive directive)
    {
        string value = directive.Args[0];
        (string host, int port) = ParseStreamHostPort(directive, value);
        if (host == "*" || value.Contains('$') || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw ConfigException.InvalidValue(directive, value);
        }

        return (host, port);
    }

    private static (string Host, int Port) ParseStreamHostPort(Directive directive, string value)
    {
        string host;
        string portText;
        if (value.StartsWith('[', StringComparison.Ordinal))
        {
            int close = value.IndexOf(']');
            if (close < 0 || close + 1 >= value.Length || value[close + 1] != ':')
            {
                throw ConfigException.InvalidValue(directive, value);
            }

            host = value[1..close];
            portText = value[(close + 2)..];
        }
        else
        {
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || colon == value.Length - 1 || value.IndexOf(':') != colon)
            {
                throw ConfigException.InvalidValue(directive, value);
            }

            host = value[..colon];
            portText = value[(colon + 1)..];
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is <= 0 or > 65535)
        {
            throw new ConfigException($"invalid port in \"{value}\"", directive);
        }

        if (host.Length == 0 || host.Any(c => c is < '!' or > '~'))
        {
            throw ConfigException.InvalidValue(directive, value);
        }

        return (host, port);
    }
}
