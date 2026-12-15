using System.Security.Cryptography;
using System.Text;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Modules.Proxy;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private readonly Dictionary<string, ProxyCacheZone> _proxyCaches = [with(StringComparer.Ordinal)];

    // Directives whose values shape a cached response; a change starts a new cache partition.
    private static readonly string[] CachePolicyDirectives =
    [
        "proxy_cache", "proxy_cache_key", "proxy_cache_valid", "proxy_cache_bypass", "proxy_no_cache", "proxy_pass",
        "proxy_set_header", "proxy_hide_header", "proxy_pass_header", "proxy_redirect", "proxy_http_version",
        "proxy_pass_request_headers", "proxy_ignore_headers",
    ];

    private void CompileProxyCaches(Scope http)
    {
        HashSet<string> paths = [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
        foreach (Directive d in http.Block.All("proxy_cache_path"))
        {
            if (string.IsNullOrWhiteSpace(d.Args[0]) || d.Args[0].Contains('$'))
            {
                throw ConfigException.InvalidValue(d, d.Args[0]);
            }

            string path = Path.GetFullPath(_paths.Resolve(d.Args[0]));
            if (!paths.Add(path))
            {
                throw new ConfigException($"duplicate proxy_cache_path \"{d.Args[0]}\"", d);
            }

            string? name = null;
            long keys = 0;
            long? max = null;
            TimeSpan? inactive = null;
            int[]? levels = null;
            foreach (string? option in d.Args.Skip(1))
            {
                switch (option.Split('=', 2))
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
                    case ["levels", var spec] when levels is null:
                        levels = ParseLevels(d, spec);
                        break;
                    case ["use_temp_path", "on" or "off"]:
                        // Bodies are always written to a temporary file inside the cache path, then renamed.
                        break;
                    case [var tuning, _] when tuning is "loader_files" or "loader_sleep" or "loader_threshold" or
                        "manager_files" or "manager_sleep" or "manager_threshold":
                        Warn($"\"{tuning}\" of \"proxy_cache_path\" is ignored; the index is loaded and trimmed in process", d);
                        break;
                    default:
                        throw ConfigException.InvalidValue(d, option);
                }
            }

            if (name is null || !_proxyCaches.TryAdd(name, new ProxyCacheZone(keys, max ?? 1L << 40, inactive ?? TimeSpan.FromMinutes(10), path, levels)))
            {
                throw new ConfigException("missing or duplicate proxy cache keys_zone", d);
            }
        }

        _ = ParseProxyCache(http, "http");
    }

    private static int[] ParseLevels(Directive d, string spec)
    {
        string[] parts = spec.Split(':');
        return parts.Length <= 3 && parts.All(p => p is "1" or "2") ? [.. parts.Select(p => p[0] - '0')] : throw ConfigException.InvalidValue(d, "levels=" + spec);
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

    /// <param name="identity">The server and location the settings belong to, part of the cache partition.</param>
    private ProxyCacheSettings? ParseProxyCache(Scope scope, string identity)
    {
        foreach (string name in (string[])["proxy_cache", "proxy_cache_valid", "proxy_cache_key", "proxy_cache_lock", "proxy_cache_lock_timeout",
            "proxy_cache_use_stale", "proxy_cache_revalidate", "proxy_cache_background_update"])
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
        StaleConditions useStale = ParseUseStale(scope.Get("proxy_cache_use_stale"));
        bool revalidate = scope.Flag("proxy_cache_revalidate", false);
        bool background = scope.Flag("proxy_cache_background_update", false);
        if (scope.Get("proxy_cache") is not { } cache || cache.Args[0] == "off")
        {
            return null;
        }

        if (!_proxyCaches.TryGetValue(cache.Args[0], out ProxyCacheZone? zone))
        {
            throw new ConfigException($"\"proxy_cache\" zone \"{cache.Args[0]}\" is unknown", cache);
        }

        return new ProxyCacheSettings(zone, ttl, key, bypass, noCache, cacheLock, lockTimeout, Partition(scope, identity))
        {
            UseStale = useStale,
            Revalidate = revalidate,
            BackgroundUpdate = background,
        };
    }

    /// <summary>A stable hash of the cache policy, so entries survive reloads and restarts until the policy changes.</summary>
    private static string Partition(Scope scope, string identity)
    {
        var text = new StringBuilder(identity);
        foreach (string name in CachePolicyDirectives)
        {
            foreach (Directive d in scope.GetAll(name))
            {
                _ = text.Append('\n').Append(d.Name);
                foreach (string arg in d.Args)
                {
                    _ = text.Append('\0').Append(arg);
                }
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 16);
    }

    private static StaleConditions ParseUseStale(Directive? d)
    {
        if (d is null)
        {
            return StaleConditions.None;
        }

        StaleConditions result = StaleConditions.None;
        foreach (string arg in d.Args)
        {
            result |= arg switch
            {
                "off" when d.Args.Count == 1 => StaleConditions.None,
                "error" => StaleConditions.Error,
                "timeout" => StaleConditions.Timeout,
                "invalid_header" => StaleConditions.InvalidHeader,
                "updating" => StaleConditions.Updating,
                "http_500" => StaleConditions.Http500,
                "http_502" => StaleConditions.Http502,
                "http_503" => StaleConditions.Http503,
                "http_504" => StaleConditions.Http504,
                "http_403" => StaleConditions.Http403,
                "http_404" => StaleConditions.Http404,
                "http_429" => StaleConditions.Http429,
                _ => throw ConfigException.InvalidValue(d, arg),
            };
        }

        return result;
    }
}
