using System.Net;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Mail;
using NginxSharp.Server.Model;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private List<MailSettings> CompileMail(Directive mail, HttpConfig? http)
    {
        var parent = new Scope(mail.Block!, null);
        List<MailSettings> result = [];
        foreach (Directive server in parent.Block.All("server"))
        {
            Scope scope = parent.Child(server.Block!);
            if (!scope.Flag("proxy", true))
            {
                throw new ConfigException("mail requires proxy on", server);
            }

            string? auth = scope.String("auth_http");
            if (auth is null)
            {
                throw new ConfigException("no \"auth_http\" is defined for mail server", server);
            }

            if (!Uri.TryCreate(auth.Contains("://", StringComparison.Ordinal) ? auth : "http://" + auth, UriKind.Absolute, out Uri? uri) ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                (uri.Scheme == "http" && !uri.IsLoopback))
            {
                throw new ConfigException("auth_http requires loopback HTTP or HTTPS", scope.Get("auth_http")!);
            }

            string host = scope.String("server_name") ?? "localhost";
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown || !host.All(char.IsAscii))
            {
                throw new ConfigException("invalid mail server_name", server);
            }

            if (scope.Get("listen") is null)
            {
                throw new ConfigException("missing mail listen", server);
            }

            foreach (Directive d in scope.Block.All("listen"))
            {
                if (d.Args[0].StartsWith("unix:", StringComparison.Ordinal) || (d.Args.Count == 2 && d.Arg(1) != "ssl") ||
                    (!int.TryParse(d.Arg(0), out _) && !d.Arg(0).Contains(':')))
                {
                    throw new ConfigException("expected mail listen [address:]port [ssl]", d);
                }

                ListenOptions listen = ParseListen(d);
                var endpoint = new IPEndPoint(listen.Address ?? IPAddress.Any, listen.Port);
                bool Conflicts(IPAddress address, int port) => port == endpoint.Port && (address.Equals(endpoint.Address) ||
                    address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || listen.IsWildcard);
                if (result.Any(s => Conflicts(s.Endpoint.Address, s.Endpoint.Port)) ||
                    http?.ListenGroups.Any(g => !g.Listen.Http3 && g.Listen.UnixPath is null && Conflicts(g.Listen.Address ?? IPAddress.Any, g.Listen.Port)) == true)
                {
                    throw new ConfigException("duplicate mail listener", d);
                }

                if (!listen.Ssl && !IPAddress.IsLoopback(endpoint.Address))
                {
                    throw new ConfigException("plaintext mail listeners require a loopback address; use listen ... ssl", d);
                }

                string? protocol = scope.String("protocol") ?? listen.Port switch
                {
                    110 or 995 => "pop3",
                    143 or 993 => "imap",
                    25 or 465 or 587 => "smtp",
                    _ => null,
                };
                if (protocol is not ("pop3" or "imap" or "smtp"))
                {
                    throw new ConfigException("invalid or missing mail protocol", server);
                }

                string[] capabilities = scope.Get(protocol + "_capabilities")?.Args.ToArray() ?? [];
                if (capabilities.Any(c => c.Length == 0 || c.Any(ch => ch is < ' ' or > '~') ||
                    c.Contains("TLS", StringComparison.OrdinalIgnoreCase) || c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ConfigException("invalid or unsupported mail capability", server);
                }

                result.Add(new MailSettings(endpoint, protocol, host, capabilities, uri, Duration(scope, "auth_http_timeout", 60),
                    Duration(scope, "timeout", 60), Duration(scope, "proxy_timeout", 86400), listen.Ssl ? LoadTls(scope, server) : null,
                    scope.Flag("proxy_smtp_auth", false)));
            }
        }

        if (result.Count == 0)
        {
            throw new ConfigException("no server is defined in mail", mail);
        }

        return result;
    }

    private static TimeSpan Duration(Scope scope, string name, int seconds)
    {
        if (scope.Get(name) is not { } d)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        TimeSpan duration = NginxValues.ParseTime(d);
        return duration > TimeSpan.Zero && duration.TotalMilliseconds <= int.MaxValue ? duration : throw ConfigException.InvalidValue(d, d.Arg(0));
    }
}
