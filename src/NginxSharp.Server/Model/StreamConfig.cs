using System.Net;
using NginxSharp.Server.Upstreams;

namespace NginxSharp.Server.Model;

public enum StreamProtocol
{
    Tcp,
    Udp,
}

public sealed record StreamListenOptions(IPAddress? Address, int Port, StreamProtocol Protocol)
{
    public bool IsWildcard => Address is null || Address.Equals(IPAddress.Any) || Address.Equals(IPAddress.IPv6Any);

    public string Key => $"{Protocol}:{(Address is null ? "*" : Address)}:{Port}";

    public override string ToString() => $"{Protocol}://{(Address is null ? "*" : Address)}:{Port}";
}

public sealed record StreamProxyTarget(string Host, int Port)
{
    internal UpstreamGroup? Upstream { get; init; }

    public override string ToString() => Upstream is null ? $"{Host}:{Port}" : Upstream.Name;
}

public sealed record StreamServerConfig(StreamListenOptions Listen, StreamProxyTarget ProxyPass);

public sealed class StreamConfig
{
    public required IReadOnlyList<StreamServerConfig> Servers { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);
}
