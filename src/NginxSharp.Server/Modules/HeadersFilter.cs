using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules;

/// <summary>Header filters applied just before the response headers are sent: <c>Server</c>, <c>add_header</c>, <c>expires</c>, <c>charset</c>.</summary>
public static class HeadersFilter
{
    public const string ProductName = "NginxSharp";

    public static readonly string ProductVersion = typeof(HeadersFilter).Assembly.GetName().Version?.ToString(3) ?? "0.1.3";

    internal static string ServerSignature(string tokens)
    {
        return tokens switch
        {
            "on" or "build" => $"{ProductName}/{ProductVersion}",
            "off" or "" => ProductName,
            _ => tokens,
        };
    }

    public static void Apply(RequestContext ctx)
    {
        LocationConfig? loc = ctx.Location ?? ctx.Server?.DefaultLocation;
        HttpResponse response = ctx.Response;
        IHeaderDictionary headers = response.Headers;
        int status = response.StatusCode;
        ctx.Status = status;

        headers.Server = ServerSignature(loc?.ServerTokens ?? "on");
        if (loc is null)
        {
            return;
        }

        ApplyCharset(loc, response);

        bool success = status is 200 or 201 or 204 or 206 or 301 or 302 or 303 or 304 or 307 or 308;
        if (success && loc.Expires is { Kind: not ExpiresKind.Off } expires)
        {
            ApplyExpires(expires, headers);
        }

        foreach (HeaderRule rule in loc.AddHeaders)
        {
            if (!success && !rule.Always)
            {
                continue;
            }

            string value = rule.Value.Evaluate(ctx);
            if (value.Length == 0)
            {
                continue;
            }

            if (rule.Name.Equals("Last-Modified", StringComparison.OrdinalIgnoreCase) || rule.Name.Equals("ETag", StringComparison.OrdinalIgnoreCase))
            {
                headers[rule.Name] = value;
            }
            else
            {
                headers.Append(rule.Name, value);
            }
        }
    }

    private static void ApplyCharset(LocationConfig loc, Microsoft.AspNetCore.Http.HttpResponse response)
    {
        if (loc.Charset is null or "off" || string.IsNullOrEmpty(response.ContentType) || response.ContentType.Contains("charset=", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string media = response.ContentType.Split(';')[0].Trim().ToLowerInvariant();
        if (loc.CharsetTypes.Contains(media) || loc.CharsetTypes.Contains("*"))
        {
            response.ContentType = $"{response.ContentType}; charset={loc.Charset}";
        }
    }

    private static void ApplyExpires(ExpiresRule rule, Microsoft.AspNetCore.Http.IHeaderDictionary headers)
    {
        switch (rule.Kind)
        {
            case ExpiresKind.Epoch:
                headers.Expires = "Thu, 01 Jan 1970 00:00:01 GMT";
                headers.CacheControl = "no-cache";
                return;
            case ExpiresKind.Max:
                headers.Expires = "Thu, 31 Dec 2037 23:55:55 GMT";
                headers.CacheControl = "max-age=315360000";
                return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expiresAt;
        switch (rule.Kind)
        {
            case ExpiresKind.Modified when DateTimeOffset.TryParse(headers.LastModified.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset lm):
                expiresAt = lm + rule.Time;
                break;
            case ExpiresKind.Daily:
                DateTimeOffset today = new DateTimeOffset(DateTime.Today, DateTimeOffset.Now.Offset) + rule.Time;
                expiresAt = (today <= DateTimeOffset.Now ? today.AddDays(1) : today).ToUniversalTime();
                break;
            default:
                expiresAt = now + rule.Time;
                break;
        }

        headers.Expires = expiresAt.ToString("R", CultureInfo.InvariantCulture);
        long seconds = (long)(expiresAt - now).TotalSeconds;
        headers[HeaderNames.CacheControl] = seconds <= 0 && rule.Kind == ExpiresKind.Access && rule.Time < TimeSpan.Zero
            ? "no-cache"
            : $"max-age={Math.Max(0, seconds)}";
    }
}
