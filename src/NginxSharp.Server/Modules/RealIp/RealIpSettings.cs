using System.Net;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Compilation;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Modules.RealIp;

internal sealed class RealIpSettings(IPNetwork[] trusted, string header, bool recursive)
{
    public static RealIpSettings? Compile(Scope scope)
    {
        IReadOnlyList<Directive> sources = scope.GetAll("set_real_ip_from");
        if (scope.Get("real_ip_recursive") is { } flag && flag.Args[0] is not ("on" or "off"))
        {
            throw ConfigException.InvalidValue(flag, flag.Args[0]);
        }

        return sources.Count == 0 ? null : new RealIpSettings(
            [.. sources.Select(d => IpLiteral.Network(d.Args[0], d))],
            scope.String("real_ip_header") ?? "X-Real-IP", scope.Flag("real_ip_recursive", false));
    }

    public void Apply(RequestContext ctx)
    {
        // Always restart at the socket peer, even on location changes and internal redirects.
        ctx.RemoteAddress = ctx.OriginalRemoteAddress;
        ctx.RemotePort = ctx.OriginalRemotePort;
        if (ctx.Http.Connection.RemoteIpAddress is null || !Trusted(ctx.RemoteAddress))
        {
            return;
        }

        if (header.Equals("proxy_protocol", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.ProxySource is { } source)
            {
                SetPeer(ctx, source);
            }

            return;
        }

        ReadOnlySpan<char> chain = ctx.Header(header).AsSpan();
        while (!chain.IsEmpty)
        {
            int comma = chain.LastIndexOf(',');
            ReadOnlySpan<char> part = chain[(comma + 1)..].Trim();
            if (!IPEndPoint.TryParse(part, out IPEndPoint? peer) || !IpLiteral.ValidEndpoint(part, peer))
            {
                break;
            }

            SetPeer(ctx, peer);
            if (!recursive || comma < 0 || !Trusted(ctx.RemoteAddress))
            {
                break;
            }

            chain = chain[..comma];
        }
    }

    private bool Trusted(IPAddress address)
    {
        foreach (IPNetwork network in trusted)
        {
            if (network.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    private static void SetPeer(RequestContext ctx, IPEndPoint peer)
    {
        ctx.RemoteAddress = peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address;
        ctx.RemotePort = peer.Port;
    }
}
