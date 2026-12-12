using System.Text.RegularExpressions;
using NginxSharp.Server.Model;

namespace NginxSharp.Server.Routing;

/// <summary>
/// All servers sharing one listening socket, with the virtual host lookup of nginx:
/// exact name, longest leading wildcard, longest trailing wildcard, regex (in order), then the default server.
/// </summary>
public sealed class ListenGroup
{
    private readonly Dictionary<string, ServerConfig> _exact = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly List<(string Suffix, ServerConfig Server)> _leading = [];
    private readonly List<(string Prefix, ServerConfig Server)> _trailing = [];
    private readonly List<(Util.PcreRegex Regex, ServerConfig Server)> _regex = [];

    public ListenGroup(ListenOptions listen, IReadOnlyList<ServerConfig> servers, ServerConfig defaultServer)
    {
        Listen = listen;
        Servers = servers;
        DefaultServer = defaultServer;
        foreach (ServerConfig server in servers)
        {
            foreach (string name in server.Names)
            {
                if (name.StartsWith('~'))
                {
                    _regex.Add((Util.NginxRegex.Create(name[1..], caseless: true), server));
                }
                else if (name.StartsWith("*.", StringComparison.Ordinal))
                {
                    _leading.Add((name[1..].ToLowerInvariant(), server));
                }
                else if (name.StartsWith('.'))
                {
                    _ = _exact.TryAdd(name[1..], server);
                    _leading.Add((name.ToLowerInvariant(), server));
                }
                else if (name.EndsWith(".*", StringComparison.Ordinal))
                {
                    _trailing.Add((name[..^1].ToLowerInvariant(), server));
                }
                else
                {
                    _ = _exact.TryAdd(name, server);
                }
            }
        }

        _leading.Sort((a, b) => b.Suffix.Length.CompareTo(a.Suffix.Length));
        _trailing.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));
    }

    public ListenOptions Listen { get; }

    public IReadOnlyList<ServerConfig> Servers { get; }

    public ServerConfig DefaultServer { get; }

    public (ServerConfig Server, Match? Match, Util.PcreRegex? Regex) Find(string? host)
    {
        host ??= "";
        if (_exact.TryGetValue(host, out ServerConfig? exact))
        {
            return (exact, null, null);
        }

        if (host.Length > 0)
        {
            foreach ((string? suffix, ServerConfig? server) in _leading)
            {
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length)
                {
                    return (server, null, null);
                }
            }

            foreach ((string? prefix, ServerConfig? server) in _trailing)
            {
                if (host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && host.Length > prefix.Length)
                {
                    return (server, null, null);
                }
            }

            foreach ((Util.PcreRegex? regex, ServerConfig? server) in _regex)
            {
                Match match = regex.Match(host);
                if (match.Success)
                {
                    return (server, match, regex);
                }
            }
        }

        return (DefaultServer, null, null);
    }
}
