using System.Globalization;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Server.Util;

/// <summary>Parsers for nginx value syntaxes: sizes (<c>10m</c>), times (<c>1h30m</c>), flags.</summary>
public static class NginxValues
{
    public static bool TryParseSize(string value, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        long multiplier = char.ToLowerInvariant(value[^1]) switch
        {
            'k' => 1024L,
            'm' => 1024L * 1024,
            'g' => 1024L * 1024 * 1024,
            _ => 1,
        };
        var digits = multiplier == 1 ? value : value[..^1];
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            return false;
        }

        bytes = n * multiplier;
        return true;
    }

    public static long ParseSize(Directive d, int arg = 0) =>
        TryParseSize(d.Args[arg], out var v) ? v : throw new ConfigException($"\"{d.Name}\" directive invalid value", d);

    /// <summary>Parses nginx time values such as <c>30</c>, <c>500ms</c>, <c>1h 30m</c>, <c>1d</c>. A bare number means seconds.</summary>
    public static bool TryParseTime(string value, out TimeSpan time)
    {
        time = TimeSpan.Zero;
        var s = value.Replace(" ", "", StringComparison.Ordinal);
        if (s.Length == 0)
        {
            return false;
        }

        var i = 0;
        var total = 0.0;
        while (i < s.Length)
        {
            var start = i;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }

            if (start == i)
            {
                return false;
            }

            var n = double.Parse(s.AsSpan(start, i - start), CultureInfo.InvariantCulture);
            var unitStart = i;
            while (i < s.Length && char.IsAsciiLetter(s[i]))
            {
                i++;
            }

            var unit = s[unitStart..i];
            double? factor = unit switch
            {
                "" or "s" => 1,
                "ms" => 0.001,
                "m" => 60,
                "h" => 3600,
                "d" => 86400,
                "w" => 7 * 86400,
                "M" => 30 * 86400,
                "y" => 365 * 86400,
                _ => null,
            };
            if (factor is null)
            {
                return false;
            }

            total += n * factor.Value;
        }

        time = TimeSpan.FromSeconds(total);
        return true;
    }

    public static TimeSpan ParseTime(Directive d, int arg = 0) =>
        TryParseTime(d.Args[arg], out var v) ? v : throw new ConfigException($"\"{d.Name}\" directive invalid value", d);

    public static int ParseInt(Directive d, int arg = 0) =>
        int.TryParse(d.Args[arg], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : throw ConfigException.InvalidValue(d, d.Args[arg]);

    public static int ParseStatus(Directive d, string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v is >= 100 and <= 999
            ? v
            : throw ConfigException.InvalidValue(d, value);
}
