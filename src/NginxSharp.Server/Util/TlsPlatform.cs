using Microsoft.Win32;

namespace NginxSharp.Server.Util;

/// <summary>Facts about the platform TLS provider that the configuration compiler needs.</summary>
internal static class TlsPlatform
{
    private static readonly Lazy<TimeSpan?> Lifetime = new(ReadSessionLifetime);

    /// <summary>
    /// How long the server-side TLS provider keeps a session resumable, or <see langword="null"/> when unknown.
    /// Linux: .NET's OpenSSL shim never calls <c>SSL_CTX_set_timeout</c>, so OpenSSL's 300 second default applies.
    /// Windows: Schannel's <c>ServerCacheTime</c> (milliseconds), 10 hours when not set.
    /// </summary>
    public static TimeSpan? SessionLifetime => Lifetime.Value;

    public static bool IsTls13Suite(string name) => name is "TLS_AES_128_GCM_SHA256" or "TLS_AES_256_GCM_SHA384" or
        "TLS_CHACHA20_POLY1305_SHA256" or "TLS_AES_128_CCM_SHA256" or "TLS_AES_128_CCM_8_SHA256";

    private static TimeSpan? ReadSessionLifetime()
    {
        if (OperatingSystem.IsLinux())
        {
            return TimeSpan.FromSeconds(300);
        }

        if (OperatingSystem.IsWindows())
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL");
            return key?.GetValue("ServerCacheTime") is int ms and >= 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.FromHours(10);
        }

        return null;
    }
}
