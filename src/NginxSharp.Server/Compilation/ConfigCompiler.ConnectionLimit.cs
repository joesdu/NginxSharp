using System.Globalization;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private readonly Dictionary<string, ConnectionZone> _connectionZones = [with(StringComparer.Ordinal)];

    private void CompileConnectionZones(ConfigBlock block)
    {
        foreach (Directive d in block.All("limit_conn_zone"))
        {
            string? name = null;
            long size = 0;
            foreach (string arg in d.Args.Skip(1))
            {
                if (name is null && arg.StartsWith("zone=", StringComparison.Ordinal))
                {
                    int colon = arg.IndexOf(':', 5);
                    if (colon <= 5 || !NginxValues.TryParseSize(arg[(colon + 1)..], out size) || size < 32768)
                    {
                        throw new ConfigException($"invalid zone size \"{arg}\" (minimum 32k)", d);
                    }

                    name = arg[5..colon];
                }
                else
                {
                    throw ConfigException.InvalidValue(d, arg);
                }
            }

            if (name is null || name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            {
                throw new ConfigException("limit_conn_zone requires zone", d);
            }

            if (!_connectionZones.TryAdd(name, new ConnectionZone(name, ComplexValue.Parse(d.Args[0], _variables), size)))
            {
                throw new ConfigException($"duplicate limit_conn_zone \"{name}\"", d);
            }
        }
    }

    private ConnectionLimitSettings? CompileConnectionLimit(Scope scope)
    {
        int status = 503;
        if (scope.Get("limit_conn_status") is { } statusDirective)
        {
            status = NginxValues.ParseInt(statusDirective);
            if (status is < 400 or > 599)
            {
                throw ConfigException.InvalidValue(statusDirective, statusDirective.Args[0]);
            }
        }

        DiagnosticLevel level = DiagnosticLevel.Error;
        if (scope.Get("limit_conn_log_level") is { } log)
        {
            level = ParseLevel(log, log.Args[0]);
            if (level is < DiagnosticLevel.Info or > DiagnosticLevel.Error)
            {
                throw ConfigException.InvalidValue(log, log.Args[0]);
            }
        }

        List<ConnectionRule> rules = [];
        foreach (Directive d in scope.GetAll("limit_conn"))
        {
            if (!_connectionZones.TryGetValue(d.Args[0], out ConnectionZone? zone))
            {
                throw new ConfigException($"unknown limit_conn zone \"{d.Args[0]}\"", d);
            }

            if (!int.TryParse(d.Args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int limit) || limit <= 0)
            {
                throw ConfigException.InvalidValue(d, d.Args[1]);
            }

            if (rules.Any(r => r.Zone == zone))
            {
                throw new ConfigException("duplicate limit_conn zone", d);
            }

            rules.Add(new ConnectionRule(zone, limit));
        }

        return rules.Count == 0 ? null : new ConnectionLimitSettings([.. rules], status, level);
    }

    private static long ParseLimitRate(Scope scope, string name)
    {
        if (scope.Get(name) is not { } directive)
        {
            return 0;
        }

        long value = NginxValues.ParseSize(directive);
        return value >= 0 ? value : throw ConfigException.InvalidValue(directive, directive.Args[0]);
    }
}
