using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Modules.Proxy;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private readonly Dictionary<string, ProxyCacheZone> _proxyCaches = [with(StringComparer.Ordinal)];

    private void CompileProxyCaches(Scope http)
    {
        HashSet<string> paths = [with(StringComparer.Ordinal)];
        foreach (Directive d in http.Block.All("proxy_cache_path"))
        {
            // Memory only: the path identifies a zone, never a filesystem destination.
            if (string.IsNullOrWhiteSpace(d.Args[0]) || d.Args[0].Contains('$') || !paths.Add(d.Args[0]))
            {
                throw ConfigException.InvalidValue(d, d.Args[0]);
            }

            string? name = null;
            long keys = 0;
            long? max = null;
            TimeSpan? inactive = null;
            foreach (string? option in d.Args.Skip(1))
            {
                switch (option.Split('='))
                {
                    case ["keys_zone", var zone] when name is null && zone.Split(':') is [var id, var size] &&
                        id.Length > 0 && id != "off" && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'):
                        name = id;
                        keys = CacheSize(d, size);
                        break;
                    case ["max_size", var limit] when max is null:
                        max = CacheSize(d, limit);
                        break;
                    case ["inactive", var time] when inactive is null:
                        inactive = CacheTime(d, time);
                        break;
                    default:
                        throw ConfigException.InvalidValue(d, option);
                }
            }

            if (name is null || !_proxyCaches.TryAdd(name, new ProxyCacheZone(keys, max ?? keys, inactive ?? TimeSpan.FromMinutes(10))))
            {
                throw new ConfigException("missing or duplicate proxy cache keys_zone", d);
            }
        }

        _ = ParseProxyCache(http);
    }

    private static long CacheSize(Directive d, string value)
    {
        return value.Length <= 13 && NginxValues.TryParseSize(value, out long bytes) && bytes > 0 && bytes <= 1L << 40
            ? bytes : throw ConfigException.InvalidValue(d, value);
    }

    private static TimeSpan CacheTime(Directive d, string value, bool lockTimeout = false)
    {
        try
        {
            if (NginxValues.TryParseTime(value, out TimeSpan time) && (lockTimeout
                ? time.TotalMilliseconds is >= 0 and <= int.MaxValue
                : time > TimeSpan.Zero && time <= TimeSpan.FromDays(365)))
            {
                return time;
            }
        }
        catch (OverflowException)
        {
            // Report oversized durations as configuration errors too.
        }

        throw ConfigException.InvalidValue(d, value);
    }

    private ProxyCacheSettings? ParseProxyCache(Scope scope)
    {
        foreach (string name in (string[])["proxy_cache", "proxy_cache_valid", "proxy_cache_key", "proxy_cache_lock", "proxy_cache_lock_timeout"])
        {
            if (scope.Block.All(name).Skip(1).FirstOrDefault() is { } duplicate)
            {
                throw ConfigException.Duplicate(duplicate);
            }
        }

        TimeSpan ttl = TimeSpan.Zero;
        if (scope.Get("proxy_cache_valid") is { } valid)
        {
            if (valid.Args is not ([_] or ["200", _]))
            {
                throw ConfigException.InvalidValue(valid, valid.Args[0]);
            }

            ttl = CacheTime(valid, valid.Args[^1]);
        }

        ComplexValue Expression(Directive d, string text)
        {
            var value = ComplexValue.Parse(text, _variables);
            foreach (string variable in value.VariableNames)
            {
                if (!VariableRegistry.IsBuiltin(variable) && !_variables.IsMap(variable) &&
                    !variable.StartsWith("http_", StringComparison.Ordinal) && !variable.StartsWith("arg_", StringComparison.Ordinal) &&
                    !variable.StartsWith("cookie_", StringComparison.Ordinal) &&
                    !(d.Name == "proxy_no_cache" && variable.StartsWith("upstream_http_", StringComparison.Ordinal)))
                {
                    throw new ConfigException($"unknown \"{variable}\" variable", d);
                }
            }

            return value;
        }

        ComplexValue[] Conditions(string name) => scope.GetAll(name).SelectMany(d => d.Args.Select(a => Expression(d, a))).ToArray();
        ComplexValue? key = scope.Get("proxy_cache_key") is { } k ? Expression(k, k.Args[0]) : null;
        ComplexValue[] bypass = Conditions("proxy_cache_bypass");
        ComplexValue[] noCache = Conditions("proxy_no_cache");
        bool cacheLock = scope.Flag("proxy_cache_lock", false);
        TimeSpan lockTimeout = scope.Get("proxy_cache_lock_timeout") is { } timeout
            ? CacheTime(timeout, timeout.Args[0], lockTimeout: true) : TimeSpan.FromSeconds(5);
        if (scope.Get("proxy_cache") is not { } cache || cache.Args[0] == "off")
        {
            return null;
        }

        return _proxyCaches.TryGetValue(cache.Args[0], out ProxyCacheZone? zone)
            ? new ProxyCacheSettings(zone, ttl, key, bypass, noCache, cacheLock, lockTimeout)
            : throw new ConfigException($"\"proxy_cache\" zone \"{cache.Args[0]}\" is unknown", cache);
    }
}
