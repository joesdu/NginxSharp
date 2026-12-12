using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using NginxSharp.Server.Modules;

namespace NginxSharp.Server.Pipeline;

/// <summary>The built-in error and redirect pages nginx sends when no <c>error_page</c> applies.</summary>
public static class SpecialResponses
{
    private const string MsiePadding = "";

    public static bool HasBody(int status) => status is >= 300 and not (304 or 204);

    public static byte[] Page(int status, string serverTokens)
    {
        string reason = status switch
        {
            494 => "Request Header Or Cookie Too Large",
            495 => "The SSL certificate error",
            496 => "No required SSL certificate was sent",
            497 => "The plain HTTP request was sent to HTTPS port",
            499 => "Client Closed Request",
            _ => ReasonPhrases.GetReasonPhrase(status),
        };
        string title = string.IsNullOrEmpty(reason) ? status.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{status} {reason}";
        string signature = System.Net.WebUtility.HtmlEncode(HeadersFilter.ServerSignature(serverTokens));
        string html = $"<html>\r\n<head><title>{title}</title></head>\r\n<body>\r\n<center><h1>{title}</h1></center>\r\n<hr><center>{signature}</center>\r\n</body>\r\n</html>\r\n{MsiePadding}";
        return Encoding.ASCII.GetBytes(html);
    }
}
