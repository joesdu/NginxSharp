using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules;

/// <summary>Bounded response-body transformations for sub_filter and the safe SSI echo command.</summary>
public static partial class ResponseBodyFilter
{
    public const int MaxInputBytes = 8 * 1024 * 1024;
    public const int MaxOutputBytes = 16 * 1024 * 1024;
    public const int MaxRules = 64;
    public const int MaxTypes = 64;
    public const int MaxRuleTextLength = 4096;
    public const int MaxSsiCommands = 1024;

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool ShouldBuffer(RequestContext ctx)
    {
        LocationConfig location = ctx.Location;
        HttpResponse response = ctx.Response;
        return !location.PrometheusMetrics && location.ResponseFilters.HasBodyFilter
            && ctx.Method != "HEAD"
            && response.StatusCode is 200 or 403 or 404
            && response.Headers.ContentEncoding.Count == 0
            && MatchesType(response.ContentType, location.ResponseFilters.SubFilterTypes, location.ResponseFilters.SubFilterAllTypes);
    }

    public static byte[] Transform(RequestContext ctx, ReadOnlySpan<byte> input)
    {
        if (input.Length > MaxInputBytes)
        {
            return input.ToArray();
        }

        string text;
        try
        {
            text = Utf8.GetString(input);
        }
        catch (DecoderFallbackException)
        {
            return input.ToArray();
        }

        try
        {
            text = ApplySubFilters(ctx, text);
            if (ctx.Location.ResponseFilters.Ssi)
            {
                text = ApplySsi(ctx, text);
            }

            byte[] output = Utf8.GetBytes(text);
            return output.Length <= MaxOutputBytes ? output : input.ToArray();
        }
        catch (Exception ex) when (ex is ResponseFilterLimitException or ArgumentException or UriFormatException)
        {
            return input.ToArray();
        }
    }

    private static string ApplySubFilters(RequestContext ctx, string text)
    {
        foreach (SubFilterRule rule in ctx.Location.ResponseFilters.SubFilters)
        {
            string search = rule.Search.Evaluate(ctx);
            if (search.Length == 0)
            {
                continue;
            }

            string replacement = rule.Replacement.Evaluate(ctx);
            text = Replace(text, search, replacement, ctx.Location.ResponseFilters.SubFilterOnce);
        }

        return text;
    }

    private static string Replace(string text, string search, string replacement, bool once)
    {
        int first = text.IndexOf(search, StringComparison.OrdinalIgnoreCase);
        if (first < 0)
        {
            return text;
        }

        var output = new StringBuilder(Math.Min(MaxOutputBytes, text.Length + replacement.Length));
        int position = 0;
        do
        {
            int prefixLength = first - position;
            if ((long)output.Length + prefixLength + replacement.Length > MaxOutputBytes)
            {
                throw new ResponseFilterLimitException();
            }

            _ = output.Append(text, position, prefixLength).Append(replacement);
            position = first + search.Length;
            if (once)
            {
                break;
            }

            first = text.IndexOf(search, position, StringComparison.OrdinalIgnoreCase);
        }
        while (first >= 0);

        int suffixLength = text.Length - position;
        if ((long)output.Length + suffixLength > MaxOutputBytes)
        {
            throw new ResponseFilterLimitException();
        }

        _ = output.Append(text, position, suffixLength);
        return output.ToString();
    }

    private static string ApplySsi(RequestContext ctx, string text)
    {
        int commands = 0;
        int position = 0;
        StringBuilder? output = null;
        while (true)
        {
            int start = text.IndexOf("<!--", position, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            int end = text.IndexOf("-->", start + 4, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            ReadOnlySpan<char> body = text.AsSpan(start + 4, end - start - 4).Trim();
            if (!body.StartsWith("# echo", StringComparison.OrdinalIgnoreCase) || (body.Length > 6 && !char.IsWhiteSpace(body[6])))
            {
                position = end + 3;
                continue;
            }

            if (++commands > MaxSsiCommands)
            {
                throw new ResponseFilterLimitException();
            }

            if (!TryParseEcho(body[6..], out string? variable, out string? fallback, out string encoding))
            {
                position = end + 3;
                continue;
            }

            if (!VariableRegistry.TryGetSafe(variable, ctx, out string? value))
            {
                value = fallback ?? "(none)";
            }

            string rendered = Encode(value ?? fallback ?? "(none)", encoding);
            int prefixLength = start - position;
            if ((long)(output?.Length ?? 0) + prefixLength + rendered.Length > MaxOutputBytes)
            {
                throw new ResponseFilterLimitException();
            }

            (output ??= new StringBuilder(Math.Min(MaxOutputBytes, text.Length))).Append(text, position, prefixLength).Append(rendered);
            position = end + 3;
        }

        if (output is null)
        {
            return text;
        }

        int suffixLength = text.Length - position;
        if ((long)output.Length + suffixLength > MaxOutputBytes)
        {
            throw new ResponseFilterLimitException();
        }

        _ = output.Append(text, position, suffixLength);
        return output.ToString();
    }

    private static bool TryParseEcho(ReadOnlySpan<char> attributes, out string variable, out string? fallback, out string encoding)
    {
        variable = "";
        fallback = null;
        encoding = "entity";
        int i = 0;
        while (i < attributes.Length)
        {
            while (i < attributes.Length && char.IsWhiteSpace(attributes[i]))
            {
                i++;
            }

            int nameStart = i;
            while (i < attributes.Length && (char.IsAsciiLetterOrDigit(attributes[i]) || attributes[i] is '_' or '-'))
            {
                i++;
            }

            if (i == nameStart)
            {
                return false;
            }

            string name = attributes[nameStart..i].ToString();
            while (i < attributes.Length && char.IsWhiteSpace(attributes[i]))
            {
                i++;
            }

            if (i >= attributes.Length || attributes[i++] != '=')
            {
                return false;
            }

            while (i < attributes.Length && char.IsWhiteSpace(attributes[i]))
            {
                i++;
            }

            if (i >= attributes.Length || attributes[i] is not ('"' or '\''))
            {
                return false;
            }

            char quote = attributes[i++];
            int valueStart = i;
            int valueEnd = attributes[i..].IndexOf(quote);
            if (valueEnd < 0)
            {
                return false;
            }

            string value = attributes.Slice(valueStart, valueEnd).ToString();
            i += valueEnd + 1;
            switch (name.ToLowerInvariant())
            {
                case "var":
                    variable = value.TrimStart('$');
                    break;
                case "default":
                    fallback = value;
                    break;
                case "encoding":
                    encoding = value.ToLowerInvariant();
                    break;
            }
        }

        return variable.Length > 0 && variable.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static string Encode(string value, string encoding) => encoding switch
    {
        "none" => value,
        "url" => Uri.EscapeDataString(value),
        "entity" => WebUtility.HtmlEncode(value),
        _ => value,
    };

    private static bool MatchesType(string? contentType, HashSet<string> types, bool allTypes)
    {
        if (allTypes)
        {
            return !string.IsNullOrEmpty(contentType);
        }

        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        int semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        string media = (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim();
        return types.Contains(media);
    }

    private sealed class ResponseFilterLimitException : Exception;
}
