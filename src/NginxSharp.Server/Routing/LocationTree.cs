using System.Text.RegularExpressions;
using NginxSharp.Server.Model;

namespace NginxSharp.Server.Routing;

/// <summary>Result of a location lookup: the matched location and, for regex locations, the match.</summary>
public readonly record struct LocationMatch(LocationConfig? Location, Match? RegexMatch, bool Final);

/// <summary>
/// The locations of one level (server or enclosing location), searched with the same algorithm as
/// <c>ngx_http_core_find_location</c>: exact match, longest prefix (recursing into nested locations),
/// then regular expressions in configuration order unless the prefix was marked <c>^~</c>.
/// </summary>
public sealed class LocationTree
{
    public static readonly LocationTree Empty = new([], false);

    private readonly Dictionary<string, LocationConfig> _exact;
    private readonly LocationConfig[] _prefix;
    private readonly LocationConfig[] _regex;
    private readonly StringComparison _comparison;

    public LocationTree(IReadOnlyList<LocationConfig> locations, bool caseInsensitive)
    {
        _comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        _exact = [with(caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
        foreach (LocationConfig? l in locations.Where(l => l.Kind == LocationKind.Exact))
        {
            _ = _exact.TryAdd(l.Pattern, l);
        }

        _prefix = [.. locations.Where(l => l.Kind is LocationKind.Prefix or LocationKind.PrefixNoRegex).OrderByDescending(l => l.Pattern.Length)];
        _regex = [.. locations.Where(l => l.IsRegex)];
        All = locations;
    }

    public IReadOnlyList<LocationConfig> All { get; }

    public bool IsEmpty => All.Count == 0;

    public LocationMatch Find(string uri)
    {
        if (_exact.TryGetValue(uri, out LocationConfig? exact))
        {
            return new LocationMatch(exact, null, true);
        }

        LocationConfig? found = null;
        foreach (LocationConfig p in _prefix)
        {
            if (uri.StartsWith(p.Pattern, _comparison))
            {
                found = p;
                break;
            }
        }

        bool noRegex = false;
        if (found is not null)
        {
            noRegex = found.Kind == LocationKind.PrefixNoRegex;
            if (found.Nested is { IsEmpty: false } nested)
            {
                LocationMatch inner = nested.Find(uri);
                if (inner.Final)
                {
                    return inner;
                }

                found = inner.Location ?? found;
            }
        }

        if (!noRegex)
        {
            foreach (LocationConfig r in _regex)
            {
                Match match = r.Regex!.Match(uri);
                if (match.Success)
                {
                    return new LocationMatch(r, match, true);
                }
            }
        }

        return new LocationMatch(found, null, false);
    }

    /// <summary>
    /// nginx "auto redirect": a request for <c>/dir</c> is redirected to <c>/dir/</c> when <c>location /dir/</c>
    /// is handled by <c>proxy_pass</c> and nothing else matched exactly.
    /// </summary>
    public bool NeedsAutoRedirect(string uri)
    {
        string withSlash = uri + "/";
        return _prefix.Any(p => p.Proxy is not null && string.Equals(p.Pattern, withSlash, _comparison));
    }
}
