using System.Net.Security;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Model;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private readonly Dictionary<Directive, CipherSuitesPolicy> _cipherPolicies = [];

    private void ValidateTlsOptions(ConfigBlock block)
    {
        foreach (Directive directive in block.Directives)
        {
            switch (directive.Name)
            {
                case "ssl_session_cache":
                    if (directive.Args is not ["off" or "none" or "builtin"])
                    {
                        throw new ConfigException("\"ssl_session_cache\" supports only off, none or builtin; shared and sized caches are unavailable", directive);
                    }
                    break;
                case "ssl_session_timeout":
                    if (NginxValues.ParseTime(directive) <= TimeSpan.Zero)
                    {
                        throw ConfigException.InvalidValue(directive, directive.Args[0]);
                    }
                    // A platform-managed cache may retain sessions longer than requested.
                    Warn("\"ssl_session_timeout\" cannot set the platform session lifetime; TLS resumption is disabled instead", directive);
                    break;
                case "ssl_prefer_server_ciphers" when directive.Args[0] == "on":
                    throw new ConfigException("\"ssl_prefer_server_ciphers on\" cannot be enforced by the TLS provider", directive);
                case "ssl_ciphers":
                    if (!OperatingSystem.IsLinux())
                    {
                        throw new ConfigException("\"ssl_ciphers\" requires Linux with OpenSSL", directive);
                    }

                    _cipherPolicies.Add(directive, CompileCiphers(directive));
                    break;
            }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static CipherSuitesPolicy CompileCiphers(Directive directive)
    {
        List<TlsCipherSuite> suites = [];
        foreach (string token in directive.Args[0].Split(':'))
        {
            TlsCipherSuite suite = token switch
            {
                "ECDHE-RSA-AES128-GCM-SHA256" or "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256" => TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
                "ECDHE-RSA-AES256-GCM-SHA384" or "TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384" => TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
                "ECDHE-ECDSA-AES128-GCM-SHA256" or "TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256" => TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
                "ECDHE-ECDSA-AES256-GCM-SHA384" or "TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384" => TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
                "ECDHE-RSA-CHACHA20-POLY1305" or "TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256" => TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
                "ECDHE-ECDSA-CHACHA20-POLY1305" or "TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256" => TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256,
                _ => throw ConfigException.InvalidValue(directive, token),
            };
            if (!suites.Contains(suite))
            {
                suites.Add(suite);
            }
        }

        // ssl_ciphers controls pre-1.3 suites. Keep TLS 1.3 available when enabled.
        int requested = suites.Count;
        suites.AddRange([TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256, TlsCipherSuite.TLS_AES_128_GCM_SHA256]);
        try
        {
            var policy = new CipherSuitesPolicy(suites);
            if (suites.Take(requested).Except(policy.AllowedCipherSuites).Any())
            {
                throw new ConfigException("requested \"ssl_ciphers\" unavailable in OpenSSL", directive);
            }

            return policy;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            throw new ConfigException($"cannot apply \"ssl_ciphers\": {ex.Message}", directive);
        }
    }

    private TlsHandshakePolicy CompileHandshakePolicy(Scope scope, List<ListenOptions> listens, Directive server)
    {
        bool resume = scope.String("ssl_session_cache") is not ("off" or "none") &&
            scope.Flag("ssl_session_tickets", true) && scope.Get("ssl_session_timeout") is null;
        CipherSuitesPolicy? ciphers = OperatingSystem.IsLinux() && scope.Get("ssl_ciphers") is { } directive ? _cipherPolicies[directive] : null;
        if (listens.Any(l => l.Http3) && (!resume || ciphers is not null))
        {
            throw new ConfigException("custom TLS session or cipher policy is not supported on QUIC listeners", server);
        }

        return new TlsHandshakePolicy(resume, ciphers);
    }
}
