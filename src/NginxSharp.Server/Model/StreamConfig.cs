using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using NginxSharp.Server.Upstreams;

namespace NginxSharp.Server.Model;

public enum StreamProtocol
{
    Tcp,
    Udp,
}

public sealed record StreamListenOptions(IPAddress? Address, int Port, StreamProtocol Protocol)
{
    /// <summary>The path of a <c>listen unix:</c> socket.</summary>
    public string? UnixPath { get; init; }

    /// <summary><c>listen ... ssl</c>: terminate TLS before proxying.</summary>
    public bool Ssl { get; init; }

    public bool IsWildcard => UnixPath is null && (Address is null || Address.Equals(IPAddress.Any) || Address.Equals(IPAddress.IPv6Any));

    public string Key => UnixPath is not null ? $"unix:{UnixPath}" : $"{Protocol}:{(Address is null ? "*" : Address)}:{Port}";

    public override string ToString() => UnixPath is not null ? $"unix:{UnixPath}" : $"{Protocol}://{(Address is null ? "*" : Address)}:{Port}";
}

public sealed record StreamProxyTarget(string Host, int Port)
{
    internal UpstreamGroup? Upstream { get; init; }

    /// <summary>The path of a <c>proxy_pass unix:</c> socket.</summary>
    public string? UnixPath { get; init; }

    public override string ToString() => Upstream?.Name ?? (UnixPath is not null ? $"unix:{UnixPath}" : $"{Host}:{Port}");
}

public sealed record StreamServerConfig(StreamListenOptions Listen, StreamProxyTarget ProxyPass)
{
    /// <summary>Certificates and client verification for <c>listen ... ssl</c>.</summary>
    public TlsSettings? Tls { get; init; }

    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary><c>proxy_ssl on</c>: TLS towards the upstream.</summary>
    internal StreamUpstreamTls? UpstreamTls { get; init; }

    private SslStreamCertificateContext? _certificate;

    internal SslServerAuthenticationOptions ServerOptions()
    {
        TlsSettings tls = Tls!;
        // Stream servers have no server_name, so the first certificate is served to every client.
        SslStreamCertificateContext certificate = LazyInitializer.EnsureInitialized(ref _certificate,
            () => SslStreamCertificateContext.Create(tls.Certificates[0], null, offline: true));
        var options = new SslServerAuthenticationOptions
        {
            ServerCertificateContext = certificate,
            EnabledSslProtocols = tls.Protocols,
            ClientCertificateRequired = tls.ClientCertificate != ClientCertificatePolicy.Off,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is null
                ? tls.ClientCertificate != ClientCertificatePolicy.Required
                : tls.ValidateClientCertificate(certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData())),
        };
        tls.Handshake.Apply(options);
        return options;
    }
}

/// <summary>The <c>proxy_ssl_*</c> settings of a stream server.</summary>
internal sealed record StreamUpstreamTls(SslProtocols Protocols, bool Verify, int VerifyDepth, X509Certificate2[] TrustedAuthorities, string? Name, bool ServerName)
{
    public X509Certificate2? ClientCertificate { get; init; }

    public SslClientAuthenticationOptions ClientOptions(string host)
    {
        string name = Name ?? host;
        return new SslClientAuthenticationOptions
        {
            // Without proxy_ssl_server_name nginx sends no SNI; the name is still checked when verifying.
            TargetHost = ServerName ? name : "",
            EnabledSslProtocols = Protocols,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificates = ClientCertificate is null ? null : [ClientCertificate],
            RemoteCertificateValidationCallback = (_, certificate, _, _) => !Verify || certificate is not null && Validate(certificate, name),
        };
    }

    private bool Validate(X509Certificate certificate, string name)
    {
        using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        if (!leaf.MatchesHostname(name, allowWildcards: true, allowCommonName: true))
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(TrustedAuthorities);
        chain.ChainPolicy.ExtraStore.AddRange(TrustedAuthorities);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(leaf) && chain.ChainElements.Count <= VerifyDepth + 1;
    }
}

public sealed class StreamConfig
{
    public required IReadOnlyList<StreamServerConfig> Servers { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);
}
