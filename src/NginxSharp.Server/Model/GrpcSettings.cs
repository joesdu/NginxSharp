using NginxSharp.Server.Upstreams;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Model;

/// <summary>Merged settings of a location containing <c>grpc_pass</c>.</summary>
public sealed class GrpcSettings
{
    public required ComplexValue Target { get; init; }

    public ProxyTarget? StaticTarget { get; init; }

    public required IReadOnlyList<(string Name, ComplexValue Value)> SetHeaders { get; init; }

    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public required LocationKind LocationKind { get; init; }

    public required string LocationPrefix { get; init; }
}
