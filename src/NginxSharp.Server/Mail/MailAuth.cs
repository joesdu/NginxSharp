using System.Net;
using NginxSharp.Server.Model;

namespace NginxSharp.Server.Mail;

internal sealed record MailSettings(IPEndPoint Endpoint, string Protocol, string ServerName, string[] Capabilities,
    Uri AuthUri, TimeSpan AuthTimeout, TimeSpan Timeout, TimeSpan ProxyTimeout, TlsSettings? Tls, bool SmtpAuth);

internal static class MailAuth
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        MaxResponseHeadersLength = 16,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public static async Task<IPEndPoint?> AuthenticateAsync(MailSettings settings, IPEndPoint peer, string user, string password, CancellationToken token)
    {
        if (user.Length == 0 || password.Length == 0 || user.Any(char.IsControl) || password.Any(char.IsControl))
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(settings.AuthTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.AuthUri);
        request.Headers.Add("Auth-Method", "plain");
        request.Headers.Add("Auth-Protocol", settings.Protocol);
        request.Headers.Add("Auth-User", Uri.EscapeDataString(user));
        request.Headers.Add("Auth-Pass", Uri.EscapeDataString(password));
        request.Headers.Add("Auth-Login-Attempt", "1");
        request.Headers.Add("Client-IP", peer.Address.ToString());
        if (settings.Tls is not null)
        {
            request.Headers.Add("Auth-SSL", "on");
        }

        using HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        string? Header(string name) => response.Headers.TryGetValues(name, out IEnumerable<string>? values) && values.ToArray() is [var single] ? single : null;
        return response.StatusCode != HttpStatusCode.OK || Header("Auth-Status") != "OK" ||
            !IPAddress.TryParse(Header("Auth-Server"), out IPAddress? address) || !IPAddress.IsLoopback(address) ||
            !ushort.TryParse(Header("Auth-Port"), out ushort port) || port == 0 || port == settings.Endpoint.Port ||
            response.Headers.Contains("Auth-User") || response.Headers.Contains("Auth-Pass")
            ? null
            : new IPEndPoint(address, port);
    }
}
