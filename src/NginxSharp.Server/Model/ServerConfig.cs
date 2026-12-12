using System.Net;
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

public sealed record TlsSettings(X509Certificate2[] Certificates, SslProtocols Protocols);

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

    public bool MergeSlashes { get; init; } = true;

    public override string ToString() => $"server {PrimaryName}";
}
