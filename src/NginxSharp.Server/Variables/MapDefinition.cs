using System.Text.RegularExpressions;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Variables;

/// <summary>A compiled <c>map $source $variable { ... }</c> block.</summary>
public sealed class MapDefinition(string variable)
{
    private readonly Dictionary<string, ComplexValue> _exact = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly List<(string Suffix, ComplexValue Value)> _leadingWildcards = [];
    private readonly List<(string Prefix, ComplexValue Value)> _trailingWildcards = [];
    private readonly List<(PcreRegex Regex, ComplexValue Value)> _regexes = [];
    private ComplexValue _source = ComplexValue.Literal("");
    private ComplexValue _default = ComplexValue.Literal("");
    private bool _volatile;

    public string Variable { get; } = variable;

    public static string VariableName(Directive d, string arg) => arg.Length > 1 && arg[0] == '$' ? arg[1..] : throw new ConfigException($"invalid variable name \"{arg}\"", d);

    public void Compile(Directive map, VariableRegistry variables)
    {
        _source = ComplexValue.Parse(map.Args[0], variables);
        bool hostnames = false;
        foreach (Directive entry in map.Block!.Directives)
        {
            string key = entry.Name;
            switch (key)
            {
                case "hostnames" when entry.Args.Count == 0:
                    hostnames = true;
                    continue;
                case "volatile" when entry.Args.Count == 0:
                    _volatile = true;
                    continue;
            }

            if (entry.Args.Count != 1)
            {
                throw new ConfigException("invalid number of the map parameters", entry);
            }

            var value = ComplexValue.Parse(entry.Args[0], variables);
            if (key == "default")
            {
                _default = value;
            }
            else if (key.Length > 1 && key[0] == '~')
            {
                bool caseless = key.Length > 2 && key[1] == '*';
                _regexes.Add((NginxRegex.Create(key[(caseless ? 2 : 1)..], caseless, entry), value));
            }
            else if (hostnames && key.StartsWith("*.", StringComparison.Ordinal))
            {
                _leadingWildcards.Add((key[1..].ToLowerInvariant(), value));
            }
            else if (hostnames && key.StartsWith('.'))
            {
                _ = _exact.TryAdd(key[1..], value);
                _leadingWildcards.Add((key.ToLowerInvariant(), value));
            }
            else if (hostnames && key.EndsWith(".*", StringComparison.Ordinal))
            {
                _trailingWildcards.Add((key[..^1].ToLowerInvariant(), value));
            }
            else
            {
                key = key.Length > 0 && key[0] == '\\' ? key[1..] : key;
                if (!_exact.TryAdd(key, value))
                {
                    throw new ConfigException($"conflicting parameter \"{key}\"", entry);
                }
            }
        }

        _leadingWildcards.Sort((a, b) => b.Suffix.Length.CompareTo(a.Suffix.Length));
        _trailingWildcards.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));
    }

    public string? Evaluate(RequestContext ctx)
    {
        string cacheKey = "\0map:" + Variable;
        if (!_volatile && ctx.GetVariable(cacheKey) is { } cached)
        {
            return cached;
        }

        string result = Find(ctx);
        if (!_volatile)
        {
            ctx.SetVariable(cacheKey, result);
        }

        return result;
    }

    private string Find(RequestContext ctx)
    {
        string input = _source.Evaluate(ctx);
        if (_exact.TryGetValue(input, out ComplexValue? value))
        {
            return value.Evaluate(ctx);
        }

        string lower = input.ToLowerInvariant();
        foreach ((string? suffix, ComplexValue? v) in _leadingWildcards)
        {
            if (lower.EndsWith(suffix, StringComparison.Ordinal))
            {
                return v.Evaluate(ctx);
            }
        }

        foreach ((string? prefix, ComplexValue? v) in _trailingWildcards)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
            {
                return v.Evaluate(ctx);
            }
        }

        foreach ((PcreRegex? regex, ComplexValue? v) in _regexes)
        {
            Match match = regex.Match(input);
            if (match.Success)
            {
                ctx.SetCaptures(regex, match);
                return v.Evaluate(ctx);
            }
        }

        return _default.Evaluate(ctx);
    }
}
