using System.Globalization;
using System.Net;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Model;
using NginxSharp.Server.Upstreams;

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

            if (!upstreams.TryAdd(name, CompileUpstream(upstream, stream: true)))
            {
                throw new ConfigException($"duplicate upstream \"{upstream.Args[0]}\"", upstream);
            }
        }

        List<StreamServerConfig> servers = [];
        foreach (Directive server in block.All("server"))
        {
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
            foreach (Directive listen in listens)
            {
                StreamListenOptions options = ParseStreamListen(listen);
                if (servers.Any(existing => Conflicts(existing.Listen, options)))
                {
                    throw new ConfigException("duplicate stream listener", listen);
                }

                servers.Add(new StreamServerConfig(options, target));
            }
        }

        return servers.Count == 0 ? throw new ConfigException("no server is defined in stream", stream) : new StreamConfig { Servers = servers };
    }

    private static bool Conflicts(StreamListenOptions left, StreamListenOptions right) =>
        left.Protocol == right.Protocol && left.Port == right.Port &&
        (left.IsWildcard || right.IsWildcard || left.Address!.Equals(right.Address));

    private StreamListenOptions ParseStreamListen(Directive directive)
    {
        string value = directive.Args[0];
        (string host, int port) = ParseStreamHostPort(directive, value);
        IPAddress? address = host == "*" ? null : IPAddress.TryParse(host, out IPAddress? parsed) ? parsed : ResolveListenHost(directive, host);
        StreamProtocol protocol = StreamProtocol.Tcp;
        foreach (string arg in directive.Args.Skip(1))
        {
            protocol = arg switch
            {
                "udp" when protocol == StreamProtocol.Tcp => StreamProtocol.Udp,
                "tcp" when protocol == StreamProtocol.Tcp => StreamProtocol.Tcp,
                _ => throw ConfigException.InvalidValue(directive, arg),
            };
        }

        return new StreamListenOptions(address, port, protocol);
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
        if (value.StartsWith("unix:", StringComparison.Ordinal))
        {
            throw new ConfigException("unix domain sockets are not supported in stream proxy", directive);
        }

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
