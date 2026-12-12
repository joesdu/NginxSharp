using System.Globalization;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Modules;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private readonly Dictionary<string, RateZone> _rateZones = [with(StringComparer.Ordinal)];

    private void CompileRateZones(ConfigBlock block)
    {
        foreach (Directive d in block.All("limit_req_zone"))
        {
            string? name = null;
            long size = 0;
            int rate = 0, period = 1000;
            foreach (string? arg in d.Args.Skip(1))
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
                else if (rate == 0 && arg.StartsWith("rate=", StringComparison.Ordinal))
                {
                    string value = arg[5..];
                    if (value.EndsWith("r/m", StringComparison.Ordinal) || value.EndsWith("r/s", StringComparison.Ordinal))
                    {
                        period = value[^1] == 'm' ? 60000 : 1000;
                        value = value[..^3];
                    }

                    rate = PositiveNumber(d, value);
                }
                else
                {
                    throw ConfigException.InvalidValue(d, arg);
                }
            }

            if (name is null || rate == 0)
            {
                throw new ConfigException("limit_req_zone requires zone and rate", d);
            }

            if (!_rateZones.TryAdd(name, new RateZone(name, ComplexValue.Parse(d.Args[0], _variables), size, rate, period)))
            {
                throw new ConfigException($"duplicate limit_req_zone \"{name}\"", d);
            }
        }
    }

    private RateLimitSettings? CompileRateLimit(Scope scope)
    {
        int status = 503;
        if (scope.Get("limit_req_status") is { } s)
        {
            status = PositiveNumber(s, s.Args[0]);
            if (status is < 400 or > 599)
            {
                throw ConfigException.InvalidValue(s, s.Args[0]);
            }
        }

        DiagnosticLevel level = DiagnosticLevel.Error;
        if (scope.Get("limit_req_log_level") is { } log)
        {
            level = ParseLevel(log, log.Args[0]);
            if (level is < DiagnosticLevel.Info or > DiagnosticLevel.Error)
            {
                throw ConfigException.InvalidValue(log, log.Args[0]);
            }
        }

        List<RateRule> rules = [];
        foreach (Directive d in scope.GetAll("limit_req"))
        {
            RateZone? zone = null;
            int burst = 0, delay = 0;
            foreach (string arg in d.Args)
            {
                if (zone is null && arg.StartsWith("zone=", StringComparison.Ordinal))
                {
                    if (!_rateZones.TryGetValue(arg[5..], out zone))
                    {
                        throw new ConfigException($"unknown limit_req zone \"{arg[5..]}\"", d);
                    }
                }
                else if (burst == 0 && arg.StartsWith("burst=", StringComparison.Ordinal))
                {
                    burst = PositiveNumber(d, arg[6..]);
                }
                else if (delay == 0 && arg.StartsWith("delay=", StringComparison.Ordinal))
                {
                    delay = PositiveNumber(d, arg[6..]);
                }
                else if (delay == 0 && arg == "nodelay")
                {
                    delay = int.MaxValue;
                }
                else
                {
                    throw ConfigException.InvalidValue(d, arg);
                }
            }

            if (zone is null || rules.Any(r => r.Zone == zone))
            {
                throw new ConfigException("missing or duplicate limit_req zone", d);
            }

            rules.Add(new RateRule(zone, burst, delay));
        }

        return rules.Count == 0 ? null : new RateLimitSettings([.. rules], status, scope.Flag("limit_req_dry_run", false), level);
    }

    private static int PositiveNumber(Directive d, string value)
    {
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0
            ? n : throw ConfigException.InvalidValue(d, value);
    }
}
