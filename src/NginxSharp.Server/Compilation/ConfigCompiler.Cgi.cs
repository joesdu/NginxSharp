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
            else if (d.Name is "fastcgi_read_timeout" or "uwsgi_read_timeout")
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
        if (target.Contains('$') || target.Contains('/') || target.StartsWith("unix:", StringComparison.Ordinal))
        {
            throw ConfigException.InvalidValue(pass, target);
        }

        if (!_upstreams.Named.TryGetValue(target, out Upstreams.UpstreamGroup? group))
        {
            (string host, int port) = ParseStreamEndpoint(pass);
            var peer = new Upstreams.UpstreamPeer(host, port, 1, 1, TimeSpan.FromSeconds(10), false, false);
            group = new Upstreams.UpstreamGroup(target, [peer], Upstreams.BalancerKind.RoundRobin, isImplicit: true);
        }

        CgiParameter[] parameters = [.. scope.GetAll(protocol + "_param").Select(d =>
            new CgiParameter(d.Args[0], ComplexValue.Parse(d.Args[1], _variables), d.Args.Count == 3))];
        TimeSpan timeout = scope.Get(protocol + "_read_timeout") is { } rt ? NginxValues.ParseTime(rt) : TimeSpan.FromSeconds(60);
        return new CgiSettings(protocol, group, parameters, timeout);
    }
}
