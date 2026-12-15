using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using NginxSharp.Server.Modules.Rewrite;
using NginxSharp.Server.Routing;

namespace NginxSharp.Server.Model;

/// <summary>A parsed <c>listen</c> directive.</summary>
public sealed record ListenOptions(IPAddress? Address, int Port, string? UnixPath, bool Ssl, bool Http2, bool DefaultServer)
{
    public bool Http3 { get; init; }

    public bool ProxyProtocol { get; init; }

    /// <summary>Socket identity used to group servers (<c>0.0.0.0:80</c>, <c>[::1]:443</c>, <c>unix:/tmp/s</c>).</summary>
    public string Key => UnixPath is not null ? $"unix:{UnixPath}" : $"{(Http3 ? "udp:" : "")}{FormatAddress(Address)}:{Port}";

    public bool IsWildcard => UnixPath is null && (Address is null || Address.Equals(IPAddress.Any) || Address.Equals(IPAddress.IPv6Any));

    public static string FormatAddress(IPAddress? address)
    {
        return address switch
        {
            null => "*",
            { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 } => $"[{address}]",
            _ => address.ToString(),
        };
    }
}

public enum ClientCertificatePolicy
{
    Off,
    Optional,
    OptionalNoCa,
    Required,
}

internal sealed record TlsHandshakePolicy(bool AllowResume, CipherSuitesPolicy? Ciphers)
{
    public void Apply(SslServerAuthenticationOptions options)
    {
        options.AllowTlsResume = AllowResume;
        if (Ciphers is not null)
        {
            options.CipherSuitesPolicy = Ciphers;
        }
    }

    public bool Matches(TlsHandshakePolicy other) => AllowResume == other.AllowResume &&
        (ReferenceEquals(Ciphers, other.Ciphers) || OperatingSystem.IsLinux() && Ciphers is not null && other.Ciphers is not null &&
            Ciphers.AllowedCipherSuites.SequenceEqual(other.Ciphers.AllowedCipherSuites));
}

public sealed record TlsSettings(X509Certificate2[] Certificates, SslProtocols Protocols)
{
    internal TlsHandshakePolicy Handshake { get; init; } = new(true, null);

    public ClientCertificatePolicy ClientCertificate { get; init; }

    public X509Certificate2[] ClientAuthorities { get; init; } = [];

    public int ClientVerifyDepth { get; init; } = 1;

    public bool ValidateClientCertificate(X509Certificate2 certificate)
    {
        if (ClientAuthorities.Length == 0 && ClientCertificate != ClientCertificatePolicy.OptionalNoCa)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(ClientAuthorities);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ExtraStore.AddRange(ClientAuthorities);
        _ = chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.2"));
        if (ClientCertificate == ClientCertificatePolicy.OptionalNoCa)
        {
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        }

        return chain.Build(certificate) && chain.ChainElements.Count - 2 <= ClientVerifyDepth;
    }
}

public sealed class ServerConfig
{
    public required int Index { get; init; }

    public required string[] Names { get; init; }

    public string PrimaryName => Names.Length > 0 ? Names[0] : "";

    public required IReadOnlyList<ListenOptions> Listens { get; init; }

    public RewriteProgram Rewrite { get; set; } = RewriteProgram.Empty;

    public LocationTree Locations { get; set; } = LocationTree.Empty;

    public Dictionary<string, LocationConfig> Named { get; } = [with(StringComparer.Ordinal)];

    /// <summary>Server-level configuration used when no location matches.</summary>
    public LocationConfig DefaultLocation { get; set; } = null!;

    public TlsSettings? Tls { get; init; }

    public bool Http2 { get; init; }

    /// <summary><c>http3</c>: whether HTTP/3 requests are served; off answers them with 421.</summary>
    public bool Http3 { get; init; } = true;

    /// <summary><c>quic_retry</c>: validate client addresses with a Retry packet (process-wide in MsQuic).</summary>
    public bool QuicRetry { get; init; }

    public bool MergeSlashes { get; init; } = true;

    public override string ToString() => $"server {PrimaryName}";
}
