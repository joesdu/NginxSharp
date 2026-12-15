using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Util;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class TlsPolicyTests
{
    private static RuntimeConfig Compile(string directives, TempDir dir)
    {
        TlsTests.WriteSelfSigned(dir, "local", "localhost");
        return TestConfig.Compile($$"""
            events {}
            http {
                server {
                    listen 127.0.0.1:{{TestConfig.FreePort()}} ssl;
                    ssl_certificate local.crt;
                    ssl_certificate_key local.key;
                    {{directives}}
                }
            }
            """, dir);
    }

    [TestMethod]
    public void SharedSessionCacheUsesPlatformCacheWithWarning()
    {
        using var dir = new TempDir();
        RuntimeConfig config = Compile("ssl_session_cache builtin:1000 shared:SSL:10m;", dir);
        Assert.IsTrue(config.Http!.Servers[0].Tls!.Handshake.AllowResume);
        Assert.IsTrue(config.Diagnostics.Any(d => d.Message.Contains("platform TLS session cache", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void RejectsMalformedSessionCache()
    {
        foreach (string value in (string[])["shared:SSL", "builtin:x", "shared:SSL:1k", "off builtin", "builtin builtin:10"])
        {
            using var dir = new TempDir();
            _ = Assert.ThrowsExactly<ConfigException>(() => Compile($"ssl_session_cache {value};", dir), value);
        }
    }

    [TestMethod]
    public void SessionTimeoutKeepsResumptionWhenPlatformLifetimeIsShorter()
    {
        if (TlsPlatform.SessionLifetime is not { } lifetime)
        {
            Assert.Inconclusive("platform session lifetime is unknown");
            return;
        }

        using var longer = new TempDir();
        RuntimeConfig config = Compile($"ssl_session_timeout {(long)lifetime.TotalSeconds + 1}s;", longer);
        Assert.IsTrue(config.Http!.Servers[0].Tls!.Handshake.AllowResume);

        using var shorter = new TempDir();
        config = Compile("ssl_session_timeout 1s;", shorter);
        Assert.IsFalse(config.Http!.Servers[0].Tls!.Handshake.AllowResume);
        Assert.IsTrue(config.Diagnostics.Any(d => d.Message.Contains("resumption is disabled", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void CipherListMustCoverWindowsSystemSuites()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Schannel system policy check runs on Windows");
            return;
        }

        VerifyWindowsCipherCoverage();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void VerifyWindowsCipherCoverage()
    {
        // nginx's default list allows every AES suite Windows enables by default.
        using var allowed = new TempDir();
        string[] enabled = [.. SchannelCipherSuites.Enabled.Where(n => !TlsPlatform.IsTls13Suite(n) && !n.Contains("NULL", StringComparison.Ordinal) && !n.Contains("PSK", StringComparison.Ordinal))];
        RuntimeConfig config = Compile($"ssl_ciphers {string.Join(':', enabled.Select(n => SchannelCipherSuites.Parse(n)?.ToString() ?? n))};", allowed);
        Assert.IsNull(config.Http!.Servers[0].Tls!.Handshake.Ciphers);

        if (enabled.Length > 1)
        {
            using var narrow = new TempDir();
            var ex = Assert.ThrowsExactly<ConfigException>(() => Compile($"ssl_ciphers {SchannelCipherSuites.Parse(enabled[0])};", narrow));
            Assert.Contains("Windows enables system-wide", ex.Message, StringComparison.Ordinal);
            Assert.Contains(enabled[1], ex.Message, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void CipherListBuildsLinuxPolicyInOpenSslOrder()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("CipherSuitesPolicy is applied on Linux");
            return;
        }

        using var dir = new TempDir();
        RuntimeConfig config = Compile("ssl_ciphers ECDHE+AESGCM:ECDHE+CHACHA20:!ECDSA;", dir);
        System.Net.Security.CipherSuitesPolicy policy = config.Http!.Servers[0].Tls!.Handshake.Ciphers!;
        CollectionAssert.IsSubsetOf(
            new[] { System.Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384, System.Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256 },
            policy.AllowedCipherSuites.ToArray());
        Assert.IsFalse(policy.AllowedCipherSuites.Contains(System.Net.Security.TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384));
    }

    [TestMethod]
    public void RejectsCipherListWithoutUsableSuites()
    {
        using var dir = new TempDir();
        var ex = Assert.ThrowsExactly<ConfigException>(() => Compile("ssl_ciphers PSK:aNULL;", dir));
        Assert.Contains("no usable cipher", ex.Message, StringComparison.Ordinal);
    }
}
