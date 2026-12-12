using System.Text;

namespace NginxSharp.Server.Pipeline;

/// <summary>Decodes and normalizes a request path like <c>ngx_http_parse_complex_uri</c>: percent-decoding, slash merging, dot-segment removal.</summary>
public static class UriNormalizer
{
    /// <returns>The normalized path, or <see langword="null"/> when the path is invalid (e.g. escapes above the root).</returns>
    public static string? Normalize(string rawPath, bool mergeSlashes)
    {
        if (rawPath.Length == 0 || rawPath[0] != '/')
        {
            if (rawPath == "*")
            {
                return "*";
            }

            var schemeEnd = rawPath.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0)
            {
                return null;
            }

            var slash = rawPath.IndexOf('/', schemeEnd + 3);
            rawPath = slash < 0 ? "/" : rawPath[slash..];
        }

        var decoded = Decode(rawPath);
        if (decoded is null || decoded.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        // Decoding can introduce both dot segments and repeated separators.
        if (!decoded.Contains("/.", StringComparison.Ordinal) &&
            (!mergeSlashes || !decoded.Contains("//", StringComparison.Ordinal)))
        {
            return decoded;
        }

        var segments = new List<string>();
        var parts = decoded[1..].Split('/');
        var trailingSlash = decoded.EndsWith('/') || decoded.EndsWith("/.", StringComparison.Ordinal) || decoded.EndsWith("/..", StringComparison.Ordinal);
        for (var i = 0; i < parts.Length; i++)
        {
            switch (parts[i])
            {
                case "" when mergeSlashes || i == parts.Length - 1:
                case ".":
                    continue;
                case "..":
                    if (segments.Count == 0)
                    {
                        return null;
                    }

                    segments.RemoveAt(segments.Count - 1);
                    continue;
                default:
                    segments.Add(parts[i]);
                    break;
            }
        }

        var sb = new StringBuilder("/");
        sb.AppendJoin('/', segments);
        if (trailingSlash && segments.Count > 0)
        {
            sb.Append('/');
        }

        return sb.ToString();
    }

    private static string? Decode(string s)
    {
        if (!s.Contains('%', StringComparison.Ordinal))
        {
            return s;
        }

        var bytes = new List<byte>(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '%' && i + 2 < s.Length && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2]))
            {
                bytes.Add((byte)Convert.ToInt32(s.Substring(i + 1, 2), 16));
                i += 2;
            }
            else if (c < 0x80)
            {
                bytes.Add((byte)c);
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    /// <summary>Escapes a decoded URI for use in a Location header or an upstream request line.</summary>
    public static string Escape(string uri)
    {
        var sb = new StringBuilder(uri.Length + 8);
        foreach (var b in Encoding.UTF8.GetBytes(uri))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || "/-._~!$&'()*+,;=:@%".Contains(c, StringComparison.Ordinal)))
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }
}
