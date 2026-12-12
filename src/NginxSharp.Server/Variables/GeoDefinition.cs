using System.Net;
using System.Net.Sockets;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Util;

namespace NginxSharp.Server.Variables;

internal sealed class GeoDefinition
{
    private sealed class Node
    {
        public Node? Zero { get; set; }
        public Node? One { get; set; }
        public string? Value { get; set; }
    }

    private readonly Node _ipv4 = new();
    private readonly Node _ipv6 = new();
    private VariableGetter? _source;
    private string _default = "";

    public void Compile(Directive geo, VariableRegistry variables)
    {
        if (geo.Args.Count == 2)
        {
            _source = variables.Resolve(MapDefinition.VariableName(geo, geo.Args[0]));
        }

        // Includes have already been expanded in place by ConfigLoader.
        foreach (Directive entry in geo.Block!.Directives)
        {
            if (entry.IsBlock || entry.Args.Count != 1)
            {
                throw new ConfigException("invalid number of the geo parameters", entry);
            }

            if (entry.Name == "default")
            {
                _default = entry.Args[0];
                continue;
            }

            IPNetwork network = IpLiteral.Network(entry.Name, entry);
            Node node = Root(network.BaseAddress);
            byte[] bytes = network.BaseAddress.GetAddressBytes();
            for (int i = 0; i < network.PrefixLength; i++)
            {
                node = (bytes[i / 8] & (128 >> (i % 8))) == 0 ? node.Zero ??= new() : node.One ??= new();
            }

            node.Value = entry.Args[0];
        }
    }

    public string Evaluate(RequestContext ctx)
    {
        IPAddress address = ctx.RemoteAddress;
        if (_source is not null)
        {
            string? text = _source(ctx);
            address = IPAddress.TryParse(text, out IPAddress? ip) && IpLiteral.ValidAddress(text, ip) ? ip : IPAddress.Broadcast;
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }
        }

        Node? node = Root(address);
        string value = node.Value ?? _default;
        Span<byte> bytes = stackalloc byte[16];
        _ = address.TryWriteBytes(bytes, out int count);
        for (int i = 0; i < count * 8; i++)
        {
            node = (bytes[i / 8] & (128 >> (i % 8))) == 0 ? node.Zero : node.One;
            if (node is null)
            {
                break;
            }

            value = node.Value ?? value;
        }

        return value;
    }

    private Node Root(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork ? _ipv4 : _ipv6;
}
