using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules.Cgi;

internal static partial class CgiHandler
{
    private sealed record CgiResponse(int Status, long? Length, List<(string Name, string Value)> Headers, ReadOnlyMemory<byte> Body);

    private static CgiResponse ParseResponse(byte[] bytes, bool allowHttp = false)
    {
        int start = 0;
        int? status = null;
        long? length = null;
        List<(string Name, string Value)> headers = [];
        HashSet<string> skip = [with(StringComparer.OrdinalIgnoreCase), "Connection", "Keep-Alive", "Proxy-Connection", "Upgrade", "Trailer", "TE"];
        while (true)
        {
            int end = Array.IndexOf(bytes, (byte)'\n', start);
            if (end is < 0 or >= 65536) throw new InvalidDataException("invalid CGI headers");
            string line = Encoding.Latin1.GetString(bytes, start, end - start).TrimEnd('\r');
            bool first = start == 0;
            start = end + 1;
            if (line.Length == 0) break;
            if (line.Any(c => c != '\t' && (c < ' ' || c > '~'))) throw new InvalidDataException("invalid CGI header characters");
            if (first && allowHttp && (line.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) || line.StartsWith("HTTP/1.0 ", StringComparison.Ordinal)))
            {
                status = ParseStatus(line[9..]);
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)))
            {
                throw new InvalidDataException("invalid CGI header name");
            }

            string name = line[..colon];
            string value = line[(colon + 1)..].Trim();
            switch (name.ToUpperInvariant())
            {
                case "STATUS" when status is null:
                    status = ParseStatus(value);
                    break;
                case "CONTENT-LENGTH" when length is null && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long size):
                    length = size;
                    break;
                case "STATUS" or "CONTENT-LENGTH" or "TRANSFER-ENCODING":
                    throw new InvalidDataException("invalid or unsupported CGI framing");
                case "CONNECTION":
                    skip.UnionWith(value.Split(',', StringSplitOptions.TrimEntries));
                    break;
                default:
                    headers.Add((name, value));
                    break;
            }
        }

        headers.RemoveAll(h => skip.Contains(h.Name));
        status ??= headers.Any(h => h.Name.Equals("Location", StringComparison.OrdinalIgnoreCase)) ? 302 : 200;
        return new CgiResponse(status.Value, length, headers, bytes.AsMemory(start));
    }

    private static int ParseStatus(string value)
    {
        if (value.Length < 3 || (value.Length > 3 && value[3] != ' ') ||
            !int.TryParse(value.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int status) || status is < 200 or > 599)
        {
            throw new InvalidDataException("invalid CGI status");
        }

        return status;
    }

    private static void ValidateResponse(CgiResponse response, string method)
    {
        if (response.Status is 204 or 304 ? !response.Body.IsEmpty :
            method != "HEAD" && response.Length is { } length && length != response.Body.Length)
        {
            throw new InvalidDataException("invalid CGI body length");
        }
    }

    private static async Task ApplyResponseAsync(RequestContext ctx, CgiResponse response)
    {
        ctx.Status = ctx.Response.StatusCode = response.Status;
        foreach ((string name, string value) in response.Headers)
        {
            ctx.Response.Headers.Append(name, value);
        }

        if (response.Status == 204) return;
        ctx.Response.ContentLength = response.Length;
        if (ctx.Method != "HEAD" && response.Status != 304)
        {
            await ctx.Response.Body.WriteAsync(response.Body, ctx.Http.RequestAborted);
        }
    }
}
