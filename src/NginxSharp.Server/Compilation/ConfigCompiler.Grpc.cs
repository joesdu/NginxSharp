using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Model;
using NginxSharp.Server.Util;
using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private GrpcSettings? ParseGrpc(Scope scope, ConfigBlock own, LocationKind kind, string pattern, LocationConfig? ifParent)
    {
        Directive? pass = own.Last("grpc_pass");
        if (pass is null)
        {
            return ifParent?.Grpc;
        }

        if (kind == LocationKind.Server)
        {
            throw new ConfigException("\"grpc_pass\" directive is not allowed here", pass);
        }

        if (scope.Get("proxy_pass") is not null)
        {
            throw new ConfigException("\"grpc_pass\" and \"proxy_pass\" directives are mutually exclusive", pass);
        }

        ComplexValue targetValue = ComplexValue.Parse(pass.Args[0], _variables);
        ProxyTarget? target = null;
        if (targetValue.IsConstant)
        {
            (ProxyTarget? parsed, string? error) = _upstreams.ParseGrpc(targetValue.Constant!);
            target = parsed ?? throw new ConfigException(error!, pass);
            if (target.Uri is not null && (kind is LocationKind.Regex or LocationKind.RegexCaseless or LocationKind.Named || ifParent is not null))
            {
                throw new ConfigException("\"grpc_pass\" cannot have URI part in location given by regular expression, or inside named location, or inside \"if\" statement", pass);
            }
        }
        else if (!pass.Args[0].StartsWith("grpc://", StringComparison.OrdinalIgnoreCase) &&
                 !pass.Args[0].StartsWith("grpcs://", StringComparison.OrdinalIgnoreCase) &&
                 !pass.Args[0].StartsWith('$'))
        {
            throw new ConfigException($"invalid URL prefix in \"{pass.Args[0]}\"", pass);
        }

        List<(string Name, ComplexValue Value)> headers =
        [
            ("Host", ComplexValue.Parse("$proxy_host", _variables)),
            ("TE", ComplexValue.Literal("trailers")),
            ("Content-Type", ComplexValue.Literal("application/grpc")),
        ];
        foreach (Directive header in scope.GetAll("grpc_set_header"))
        {
            ComplexValue value = ComplexValue.Parse(header.Args[1], _variables);
            int existing = headers.FindIndex(x => x.Name.Equals(header.Args[0], StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                headers[existing] = (header.Args[0], value);
            }
            else
            {
                headers.Add((header.Args[0], value));
            }
        }

        string prefix = kind is LocationKind.Prefix or LocationKind.PrefixNoRegex or LocationKind.Exact ? pattern : "/";
        return new GrpcSettings
        {
            Target = targetValue,
            StaticTarget = target,
            SetHeaders = headers,
            ReadTimeout = TimeSpan.FromSeconds(60),
            SendTimeout = TimeSpan.FromSeconds(60),
            ConnectTimeout = scope.Get("grpc_connect_timeout") is { } ct ? NginxValues.ParseTime(ct) : TimeSpan.FromSeconds(60),
            NextUpstream = ParseNextUpstream(scope.Get("grpc_next_upstream")),
            NextUpstreamTries = scope.Get("grpc_next_upstream_tries") is { } tries ? NginxValues.ParseInt(tries) : 0,
            NextUpstreamTimeout = scope.Get("grpc_next_upstream_timeout") is { } nt ? NginxValues.ParseTime(nt) : TimeSpan.Zero,
            LocationKind = kind,
            LocationPrefix = prefix,
        };
    }
}
