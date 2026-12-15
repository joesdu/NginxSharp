using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Model;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private static void ValidateCgi(ConfigBlock block)
    {
        foreach (Directive d in block.Directives)
        {
            if (d.Name is "fastcgi_param" or "uwsgi_param")
            {
                if (d.Args[0].Length == 0 || !d.Args[0].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                {
                    throw ConfigException.InvalidValue(d, d.Args[0]);
                }

                if (d.Args.Count == 3 && d.Args[2] != "if_not_empty")
                {
                    throw ConfigException.InvalidValue(d, d.Args[2]);
                }
            }
            else if (d.Name is "fastcgi_read_timeout" or "uwsgi_read_timeout" or "fastcgi_connect_timeout" or "uwsgi_connect_timeout" or
                "fastcgi_send_timeout" or "uwsgi_send_timeout")
            {
                if (NginxValues.ParseTime(d).TotalMilliseconds is <= 0 or > int.MaxValue)
                {
                    throw ConfigException.InvalidValue(d, d.Args[0]);
                }
            }
        }
    }

    private CgiSettings? ParseCgi(Scope scope, ConfigBlock own, LocationConfig? ifParent)
    {
        ValidateCgi(own);
        Directive? pass = own.Last("fastcgi_pass") ?? own.Last("uwsgi_pass");
        if (pass is null)
        {
            return ifParent?.Cgi;
        }

        if (own.Last("fastcgi_pass") is not null && own.Last("uwsgi_pass") is not null)
        {
            throw new ConfigException("\"fastcgi_pass\" and \"uwsgi_pass\" are mutually exclusive", pass);
        }

        string protocol = pass.Name == "fastcgi_pass" ? "fastcgi" : "uwsgi";
        string target = pass.Args[0];
        Upstreams.UpstreamGroup? group;
        if (target.Contains('$') || (target.Contains('/') && !target.StartsWith("unix:", StringComparison.Ordinal)))
        {
            throw ConfigException.InvalidValue(pass, target);
        }

        if (target.StartsWith("unix:", StringComparison.Ordinal))
        {
            group = new Upstreams.UpstreamGroup(target, [Upstreams.UpstreamPeer.Unix(ParseUnixPath(pass, target))], Upstreams.BalancerKind.RoundRobin, isImplicit: true);
        }
        else if (!_upstreams.Named.TryGetValue(target, out group))
        {
            (string host, int port) = ParseStreamEndpoint(pass);
            var peer = new Upstreams.UpstreamPeer(host, port, 1, 1, TimeSpan.FromSeconds(10), false, false);
            group = new Upstreams.UpstreamGroup(target, [peer], Upstreams.BalancerKind.RoundRobin, isImplicit: true);
        }

        CgiParameter[] parameters = [.. scope.GetAll(protocol + "_param").Select(d =>
            new CgiParameter(d.Args[0], ComplexValue.Parse(d.Args[1], _variables), d.Args.Count == 3))];
        TimeSpan Time(string name) => scope.Get($"{protocol}_{name}") is { } d ? NginxValues.ParseTime(d) : TimeSpan.FromSeconds(60);
        return new CgiSettings(protocol, group, parameters, Time("read_timeout"))
        {
            ConnectTimeout = Time("connect_timeout"),
            SendTimeout = Time("send_timeout"),
            NextUpstream = ParseNextUpstream(scope.Get(protocol + "_next_upstream")),
            NextUpstreamTries = scope.Get(protocol + "_next_upstream_tries") is { } tries ? NginxValues.ParseInt(tries) : 0,
            NextUpstreamTimeout = scope.Get(protocol + "_next_upstream_timeout") is { } nt ? NginxValues.ParseTime(nt) : TimeSpan.Zero,
            KeepConn = protocol == "fastcgi" && scope.Flag("fastcgi_keep_conn", false),
        };
    }
}
