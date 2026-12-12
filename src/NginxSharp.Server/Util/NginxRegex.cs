using System.Text;
using System.Text.RegularExpressions;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Server.Util;

/// <summary>
/// A regular expression whose groups are numbered like PCRE: named and unnamed groups share one left-to-right
/// numbering (.NET numbers unnamed groups first). Named groups are rewritten as plain groups and their names kept here.
/// </summary>
public sealed class PcreRegex(string pattern, RegexOptions options, IReadOnlyList<string?> groupNames)
    : Regex(pattern, options, TimeSpan.FromSeconds(1))
{
    /// <summary>Name of each group by number (index 0 is the whole match); <see langword="null"/> for unnamed groups.</summary>
    public IReadOnlyList<string?> GroupNames { get; } = groupNames;
}

/// <summary>Compiles PCRE-style patterns used in nginx configs into .NET regular expressions.</summary>
public static class NginxRegex
{
    public static PcreRegex Create(string pattern, bool caseless, Directive? origin = null)
    {
        RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
        if (caseless)
        {
            options |= RegexOptions.IgnoreCase;
        }

        try
        {
            (string? converted, List<string?>? names) = ConvertNamedGroups(pattern);
            return new PcreRegex(converted, options, names);
        }
        catch (ArgumentException ex)
        {
            string message = $"pcre2_compile() failed: {ex.Message} in \"{pattern}\"";
            throw origin is null ? new ConfigException(message) : new ConfigException(message, origin);
        }
    }

    /// <summary>Rewrites <c>(?&lt;n&gt;</c>, <c>(?P&lt;n&gt;</c> and <c>(?'n'</c> into <c>(</c>, recording group names in PCRE order.</summary>
    public static (string Pattern, List<string?> Names) ConvertNamedGroups(string pattern)
    {
        var sb = new StringBuilder(pattern.Length);
        List<string?> names = [null];
        bool inClass = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                _ = sb.Append(c).Append(pattern[++i]);
                continue;
            }

            if (inClass)
            {
                inClass = c != ']';
                _ = sb.Append(c);
                continue;
            }

            if (c == '[')
            {
                inClass = true;
                _ = sb.Append(c);
                if (i + 1 < pattern.Length && pattern[i + 1] == '^')
                {
                    _ = sb.Append(pattern[++i]);
                }

                if (i + 1 < pattern.Length && pattern[i + 1] == ']')
                {
                    _ = sb.Append(pattern[++i]);
                }

                continue;
            }

            if (c != '(')
            {
                _ = sb.Append(c);
                continue;
            }

            if (i + 1 >= pattern.Length || pattern[i + 1] != '?')
            {
                names.Add(null);
                _ = sb.Append(c);
                continue;
            }

            ReadOnlySpan<char> rest = pattern.AsSpan(i + 2);
            int nameStart;
            char terminator;
            if (rest.StartsWith("P<"))
            {
                nameStart = i + 4;
                terminator = '>';
            }
            else if (rest.Length > 1 && rest[0] == '<' && rest[1] is not ('=' or '!'))
            {
                nameStart = i + 3;
                terminator = '>';
            }
            else if (rest.Length > 0 && rest[0] == '\'')
            {
                nameStart = i + 3;
                terminator = '\'';
            }
            else
            {
                _ = sb.Append(c);
                continue;
            }

            int end = pattern.IndexOf(terminator, nameStart);
            if (end < 0)
            {
                _ = sb.Append(c);
                continue;
            }

            names.Add(pattern[nameStart..end]);
            _ = sb.Append('(');
            i = end;
        }

        return (sb.ToString(), names);
    }
}
