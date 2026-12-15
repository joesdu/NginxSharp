using System.Globalization;
using System.Net.Security;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Model;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Compilation;

public sealed partial class ConfigCompiler
{
    private readonly Dictionary<Directive, OpenSslCipherList.Result> _cipherLists = [];
    private readonly Dictionary<Directive, CipherSuitesPolicy> _cipherPolicies = [];
    private readonly HashSet<Directive> _resumptionTimeouts = [];

    private void ValidateTlsOptions(ConfigBlock block)
    {
        foreach (Directive directive in block.Directives)
        {
            switch (directive.Name)
            {
                case "ssl_session_cache":
                    ValidateSessionCache(directive);
                    break;
                case "ssl_session_timeout":
                    ValidateSessionTimeout(directive);
                    break;
                case "ssl_prefer_server_ciphers" when directive.Args[0] == "on":
                    throw new ConfigException("\"ssl_prefer_server_ciphers on\" cannot be enforced by the TLS provider", directive);
                case "ssl_ciphers":
                    CompileCiphers(directive);
                    break;
            }
        }
    }

    /// <summary>
    /// <c>off</c>/<c>none</c> disable resumption. <c>builtin[:size]</c> and <c>shared:name:size</c> map to the platform's
    /// in-process cache: NginxSharp runs one process, so a cache shared between workers and the builtin cache are equivalent.
    /// Sizes are managed by the TLS provider.
    /// </summary>
    private void ValidateSessionCache(Directive directive)
    {
        if (directive.Args is ["off" or "none"])
        {
            return;
        }

        bool sized = false;
        foreach (string arg in directive.Args)
        {
            string[] parts = arg.Split(':');
            bool valid = parts switch
            {
                ["builtin"] => true,
                ["builtin", var size] => size.Length > 0 && size.All(char.IsAsciiDigit) && int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out _),
                ["shared", var name, var size] => name.Length > 0 && NginxValues.TryParseSize(size, out long bytes) && bytes >= 4096,
                _ => false,
            };
            if (!valid || directive.Args.Count(a => a.StartsWith(parts[0], StringComparison.Ordinal)) > 1)
            {
                throw ConfigException.InvalidValue(directive, arg);
            }

            sized |= parts.Length > 1;
        }

        if (sized)
        {
            Warn("\"ssl_session_cache\" size and shared zone are managed by the platform TLS session cache of this single-process server", directive);
        }
    }

    /// <summary>
    /// The platform decides how long a session stays resumable. Keep resumption when that lifetime is not longer than the
    /// configured timeout (sessions then only expire earlier); otherwise disable it so no session outlives the timeout.
    /// </summary>
    private void ValidateSessionTimeout(Directive directive)
    {
        TimeSpan requested = NginxValues.ParseTime(directive);
        if (requested <= TimeSpan.Zero)
        {
            throw ConfigException.InvalidValue(directive, directive.Args[0]);
        }

        if (TlsPlatform.SessionLifetime is { } platform && platform <= requested)
        {
            return;
        }

        _ = _resumptionTimeouts.Add(directive);
        string limit = TlsPlatform.SessionLifetime is { } known ? $"is {known.TotalSeconds:0}s" : "is unknown";
        Warn($"\"ssl_session_timeout\" is shorter than the platform session lifetime, which {limit}; TLS resumption is disabled instead", directive);
    }

    private void CompileCiphers(Directive directive)
    {
        OpenSslCipherList.Result result;
        try
        {
            result = OpenSslCipherList.Evaluate(directive.Args[0]);
        }
        catch (FormatException ex)
        {
            throw new ConfigException($"cannot apply \"ssl_ciphers\": {ex.Message}", directive);
        }

        foreach (string term in result.UnknownTerms.Distinct(StringComparer.Ordinal))
        {
            Warn($"\"ssl_ciphers\" term \"{term}\" matches no cipher and is ignored", directive);
        }

        if (result.SecurityLevel is not null)
        {
            Warn("\"ssl_ciphers\" @SECLEVEL restricts ciphers only; key and certificate limits follow the TLS provider", directive);
        }

        // Suites the server cannot negotiate without PSK/SRP callbacks or certificates are left out.
        TlsCipherSuite[] suites = [.. result.Permitted
            .Where(c => (c.Kx & (OpenSslCipherList.K.Psk | OpenSslCipherList.K.RsaPsk | OpenSslCipherList.K.DhePsk | OpenSslCipherList.K.EcdhePsk | OpenSslCipherList.K.Srp)) == 0 &&
                (c.Auth & OpenSslCipherList.A.Null) == 0)
            .Select(c => c.Suite)];
        if (suites.Length == 0)
        {
            throw new ConfigException("cannot apply \"ssl_ciphers\": no usable cipher match", directive);
        }

        _cipherLists.Add(directive, result with { Ciphers = [.. result.Permitted.Where(c => suites.Contains(c.Suite))] });
        if (OperatingSystem.IsLinux())
        {
            _cipherPolicies.Add(directive, CreatePolicy(directive, suites));
        }
        else if (!OperatingSystem.IsWindows())
        {
            throw new ConfigException("\"ssl_ciphers\" requires Linux with OpenSSL or Windows", directive);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static CipherSuitesPolicy CreatePolicy(Directive directive, TlsCipherSuite[] suites)
    {
        // ssl_ciphers controls pre-1.3 suites. Keep TLS 1.3 available when enabled.
        try
        {
            return new CipherSuitesPolicy([.. suites, TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256, TlsCipherSuite.TLS_AES_128_GCM_SHA256]);
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            throw new ConfigException($"cannot apply \"ssl_ciphers\": {ex.Message}", directive);
        }
    }

    /// <summary>
    /// Schannel takes its suites from system policy. Accept <c>ssl_ciphers</c> only when every TLS 1.2-and-earlier suite the
    /// system enables is also allowed by the configured list, so no handshake can negotiate a suite the configuration excludes.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void VerifySystemCiphers(Directive directive, OpenSslCipherList.Result allowed)
    {
        HashSet<TlsCipherSuite> permitted = [.. allowed.Ciphers.Select(c => c.Suite)];
        IReadOnlyList<string> enabled;
        try
        {
            enabled = SchannelCipherSuites.Enabled;
        }
        catch (InvalidOperationException ex)
        {
            throw new ConfigException($"cannot verify \"ssl_ciphers\" against Schannel: {ex.Message}", directive);
        }

        List<string> outside = [];
        foreach (string name in enabled)
        {
            // Schannel never negotiates NULL encryption under the default RequireEncryption policy, nor PSK suites
            // without PSK credentials, so neither can be selected by this server.
            if (name.Contains("_WITH_NULL_", StringComparison.Ordinal) || name.Contains("PSK_", StringComparison.Ordinal))
            {
                continue;
            }

            if (!TlsPlatform.IsTls13Suite(name) && (SchannelCipherSuites.Parse(name) is not { } suite || !permitted.Contains(suite)))
            {
                outside.Add(name);
            }
        }

        if (outside.Count > 0)
        {
            throw new ConfigException($"\"ssl_ciphers\" excludes cipher suites that Windows enables system-wide: {string.Join(", ", outside)}; disable them (Disable-TlsCipherSuite) or allow them", directive);
        }
    }

    private TlsHandshakePolicy CompileHandshakePolicy(Scope scope, List<ListenOptions> listens, Directive server)
    {
        bool resume = scope.String("ssl_session_cache") is not ("off" or "none") &&
            scope.Flag("ssl_session_tickets", true) && (scope.Get("ssl_session_timeout") is not { } timeout || !_resumptionTimeouts.Contains(timeout));
        CipherSuitesPolicy? ciphers = null;
        if (scope.Get("ssl_ciphers") is { } directive)
        {
            if (OperatingSystem.IsLinux())
            {
                ciphers = _cipherPolicies[directive];
            }
            else if (OperatingSystem.IsWindows() && Tls12Enabled(scope))
            {
                VerifySystemCiphers(directive, _cipherLists[directive]);
            }
        }

        // QUIC is TLS 1.3 only, which ssl_ciphers does not affect, but MsQuic resumption cannot be switched off.
        if (listens.Any(l => l.Http3) && !resume)
        {
            throw new ConfigException("custom TLS session policy is not supported on QUIC listeners", server);
        }

        return new TlsHandshakePolicy(resume, ciphers);
    }

    private static bool Tls12Enabled(Scope scope) =>
        scope.Get("ssl_protocols") is not { } protocols || protocols.Args.Any(a => a is "SSLv3" or "TLSv1" or "TLSv1.1" or "TLSv1.2");
}
